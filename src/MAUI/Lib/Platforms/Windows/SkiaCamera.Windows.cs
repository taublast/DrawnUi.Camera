using DrawnUi.Camera.Platforms.Windows;
using DrawnUi.Views;
using System.Diagnostics;
using Windows.Media.Devices;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace DrawnUi.Camera;

public partial class SkiaCamera : SkiaControl
{
    private int _windowsAwaitingPostStopPreviewFrame;
    private CapturedImage _windowsPendingRecordingFrame;
    private int _windowsRecordingWorkerActive;

    public virtual void SetZoom(double value)
    {
        TextureScale = value;
        NativeControl?.SetZoom((float)value);

        if (Display != null)
        {
            Display.ZoomX = TextureScale;
            Display.ZoomY = TextureScale;
        }

        Zoomed?.Invoke(this, value);
    }

    public static void OpenFileInGallery(string imageFilePath)
    {
        Task.Run(async () =>
        {
            try
            {
                if (string.IsNullOrEmpty(imageFilePath) || !File.Exists(imageFilePath))
                {
                    Debug.WriteLine($"[SkiaCamera Windows] File not found: {imageFilePath}");
                    return;
                }

                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(imageFilePath);
                var success = await Windows.System.Launcher.LaunchFileAsync(file);

                if (!success)
                {
                    Debug.WriteLine($"[SkiaCamera Windows] Failed to launch file: {imageFilePath}");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SkiaCamera Windows] Error opening file in gallery: {ex.Message}");
            }
        });
    }

    internal void OnWindowsNativePreviewFrameBuffered()
    {
        if (System.Threading.Volatile.Read(ref _windowsAwaitingPostStopPreviewFrame) == 0)
            return;

        if (IsRecording || IsPreRecording)
            return;

        System.Threading.Interlocked.Exchange(ref _windowsAwaitingPostStopPreviewFrame, 0);
    }

    private void ResumeWindowsPreviewAfterStop()
    {
        UseRecordingFramesForPreview = false;
        SafeAction(ReleaseGpuMirrorView);
        if (NativeControl is NativeCamera cpuFramesCam)
            cpuFramesCam.CpuFramesWanted = false;

        if (NativeControl is not NativeCamera winCam)
        {
            SafeAction(() => UpdatePreview());
            return;
        }

        FrameAquired = false;

        if (winCam.HasBufferedPreviewFrame())
        {
            System.Threading.Interlocked.Exchange(ref _windowsAwaitingPostStopPreviewFrame, 0);
            SafeAction(() => UpdatePreview());
            return;
        }

        System.Threading.Interlocked.Exchange(ref _windowsAwaitingPostStopPreviewFrame, 1);
    }

    internal void OnWindowsRecordingSourceDrop()
    {
        if (!IsRecording && !IsPreRecording)
            return;

        System.Threading.Interlocked.Increment(ref _diagHardwareDrops);
    }

    /// <summary>
    /// Disposal during a recording, before anything is torn down: as on Android and iOS the recording is finalized and the
    /// file left where the encoder wrote it, without recording events. The frame being composed is waited for first
    /// (bounded): RenderFrameForRecording and ProcessFrame run on a recording thread and may use what this control or a
    /// subclass releases while disposing. A camera that is not recording is not affected.
    /// </summary>
    partial void OnWillDisposeWhileRecording()
    {
        _disposeRequested = true;
        if (!IsRecording && !IsPreRecording)
            return;
        try
        {
            if (!Task.Run(FinishRecordingForDisposeAsync).Wait(TimeSpan.FromSeconds(3)))
                Super.Log("[SkiaCamera] finishing the recording before dispose did not end within 3 s");
        }
        catch (Exception e)
        {
            Super.Log($"[SkiaCamera] finishing the recording before dispose failed: {e.Message}");
        }
    }

    private volatile bool _disposeRequested; // set before the dispose closes the recording: a start in progress ends itself

    private async Task FinishRecordingForDisposeAsync()
    {
        _frameCaptureTimer?.Dispose();
        _frameCaptureTimer = null;
        if (NativeControl is NativeCamera camera)
            camera.PreviewCaptureSuccess = null; // no further frames reach the recording
        await WaitForWindowsRecordingQueueAsync(dropPendingFrames: true); // the raster frame being composed ends first
        var encoder = Interlocked.Exchange(ref _captureVideoEncoder, null);
        StopGpuRecordingIfIdle(); // joins the GPU recorder thread: its frame being composed ends first
        await StopRecordingAudioCaptureAsync();
        if (encoder != null)
        {
            await encoder.StopAsync(); // finalizes the file
            encoder.Dispose();
        }
    }

    private void ResetWindowsRecordingQueue()
    {
        var pending = System.Threading.Interlocked.Exchange(ref _windowsPendingRecordingFrame, null);
        pending?.Dispose();
        System.Threading.Interlocked.Exchange(ref _windowsRecordingWorkerActive, 0);
    }

    private void EnqueueWindowsRecordingFrame(CapturedImage captured)
    {
        if (captured?.Image == null)
        {
            captured?.Dispose();
            return;
        }

        var previous = System.Threading.Interlocked.Exchange(ref _windowsPendingRecordingFrame, captured);
        if (previous != null)
        {
            previous.Dispose();
            System.Threading.Interlocked.Increment(ref _diagDroppedFrames);
        }

        if (System.Threading.Interlocked.CompareExchange(ref _windowsRecordingWorkerActive, 1, 0) == 0)
        {
            _ = Task.Run(ProcessWindowsRecordingQueueAsync);
        }
    }

    private async Task ProcessWindowsRecordingQueueAsync()
    {
        try
        {
            while (true)
            {
                var captured = System.Threading.Interlocked.Exchange(ref _windowsPendingRecordingFrame, null);
                if (captured == null)
                    break;

                try
                {
                    await ProcessWindowsRecordingFrameAsync(captured);
                }
                finally
                {
                    captured.Dispose();
                }
            }
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _windowsRecordingWorkerActive, 0);

            if (_windowsPendingRecordingFrame != null &&
                System.Threading.Interlocked.CompareExchange(ref _windowsRecordingWorkerActive, 1, 0) == 0)
            {
                _ = Task.Run(ProcessWindowsRecordingQueueAsync);
            }
        }
    }

    private async Task ProcessWindowsRecordingFrameAsync(CapturedImage captured)
    {
        if ((!IsPreRecording && !IsRecording) || _captureVideoEncoder is not WindowsCaptureVideoEncoder winEnc)
            return;

        // paused: the encoder writes nothing; the frame is composed only when it is the preview's source
        if (IsRecordingPaused && !(MirrorRecordingToPreview && UseRecordingFramesForPreview))
            return;

        var srcImg = captured?.Image;
        if (srcImg == null)
            return;

        var captureStartUtc = _captureVideoStartTime.Kind == DateTimeKind.Utc
            ? _captureVideoStartTime
            : _captureVideoStartTime.ToUniversalTime();
        var capturedTimeUtc = captured.Time.Kind == DateTimeKind.Utc
            ? captured.Time
            : captured.Time.ToUniversalTime();
        var elapsed = capturedTimeUtc - captureStartUtc;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;

        using (winEnc.BeginFrame(elapsed, out var canvas, out var info))
        {
            // srcImg from Windows capture is already in display orientation — no further rotation needed.
            // Fired here once the preview mirrors the recording; until the encoder is ready the live preview fires it.
            if (UseRecordingFramesForPreview)
                OnRawFrameAvailable(CreateRawCameraFrameInternal(srcImg, 0));

            if (canvas == null)
                return;

            ComposeRecordingFrame(canvas, info, srcImg, elapsed);

            _diagSubmitSw.Restart();
            await winEnc.SubmitFrameAsync();
            _diagSubmitSw.Stop();
            _diagLastSubmitMs = _diagSubmitSw.Elapsed.TotalMilliseconds;
            System.Threading.Interlocked.Increment(ref _diagSubmittedFrames);
            CalculateRecordingFps();
        }
    }

    /// <summary>
    /// Draws one recording frame: RenderFrameForRecording, then ProcessFrame and diagnostics in the recording orientation.
    /// Shared by the raster and the GPU recording paths.
    /// </summary>
    private void ComposeRecordingFrame(SKCanvas canvas, SKImageInfo info, SKImage srcImg, TimeSpan elapsed)
    {
        var rects = GetAspectFillRects(srcImg.Width, srcImg.Height, info.Width, info.Height);
        RenderFrameForRecording(canvas, srcImg, rects.src, rects.dst);

        if (ProcessFrame != null || VideoDiagnosticsOn)
        {
            var rotation = GetActiveRecordingRotation();
            var needsCheckpoint = ProcessFrame != null || (VideoDiagnosticsOn && rotation != 0);
            var checkpoint = 0;

            if (needsCheckpoint)
            {
                checkpoint = canvas.Save();
                ApplyCanvasRotation(canvas, info.Width, info.Height, rotation);
            }

            if (ProcessFrame != null)
            {
                var (frameWidth, frameHeight) = GetRotatedDimensions(info.Width, info.Height, rotation);
                var frame = new DrawableFrame
                {
                    Width = frameWidth,
                    Height = frameHeight,
                    Canvas = canvas,
                    Time = elapsed,
                    Scale = 1f
                };
                ProcessFrame.Invoke(frame);
            }

            if (VideoDiagnosticsOn)
                DrawDiagnostics(canvas, info.Width, info.Height);

            if (needsCheckpoint)
                canvas.RestoreToCount(checkpoint);
        }
    }

    private async Task WaitForWindowsRecordingQueueAsync(bool dropPendingFrames)
    {
        if (dropPendingFrames)
        {
            var pending = System.Threading.Interlocked.Exchange(ref _windowsPendingRecordingFrame, null);
            pending?.Dispose();
        }

        var retries = 0;
        while (System.Threading.Volatile.Read(ref _windowsRecordingWorkerActive) != 0 ||
               (!dropPendingFrames && _windowsPendingRecordingFrame != null))
        {
            if (retries++ >= 100)
                break;

            await Task.Delay(10);
        }

        if (dropPendingFrames)
        {
            var pending = System.Threading.Interlocked.Exchange(ref _windowsPendingRecordingFrame, null);
            pending?.Dispose();
        }
    }

    public virtual Metadata CreateMetadata()
    {
        return new Metadata()
        {
            Software = "SkiaCamera Windows",
            Vendor = Environment.MachineName,
            Model = Environment.OSVersion.ToString(),
        };
    }

    protected virtual void CreateNative()
    {
        if (!IsOn || NativeControl != null)
        {
            Debug.WriteLine($"[SkiaCameraWindows] CreateNative skipped - IsOn: {IsOn}, NativeControl exists: {NativeControl != null}");
            return;
        }

        Debug.WriteLine("[SkiaCameraWindows] Creating native camera...");
        NativeControl = new NativeCamera(this);
        Debug.WriteLine("[SkiaCameraWindows] Native camera created");

        NativeControl?.ApplyDeviceOrientation(DeviceRotation);
    }


    protected async Task<List<string>> GetAvailableAudioCodecsPlatform()
    {
        var codecNames = new List<string>();
        try
        {
            var query = new Windows.Media.Core.CodecQuery();
            var codecs = await query.FindAllAsync(Windows.Media.Core.CodecKind.Audio, Windows.Media.Core.CodecCategory.Encoder, null);

            var aacGuid = new Guid("00001610-0000-0010-8000-00aa00389b71");

            foreach (var codec in codecs)
            {
                // Clean up display name (optional, but helpful if they are verbose like "Microsoft AAC Encoder")
                codecNames.Add(codec.DisplayName);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SkiaCameraWindows] GetAvailableAudioCodecsPlatform error: {ex.Message}");
        }
        return codecNames;
    }


    protected async Task<List<string>> GetAvailableAudioDevicesPlatform()
    {
        var deviceNames = new List<string>();
        try
        {
            var devices = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Devices.Enumeration.DeviceClass.AudioCapture);
            foreach (var device in devices)
            {
                deviceNames.Add(device.Name);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SkiaCameraWindows] GetAvailableAudioDevicesPlatform error: {ex.Message}");
        }
        return deviceNames;
    }

    protected async Task<List<CameraInfo>> GetAvailableCamerasPlatform(bool refresh)
    {
        var cameras = new List<CameraInfo>();

        try
        {
            var devices = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Devices.Enumeration.DeviceClass.VideoCapture);

            for (int i = 0; i < devices.Count; i++)
            {
                var device = devices[i];
                var position = CameraPosition.Default;

                if (device.EnclosureLocation?.Panel != null)
                {
                    position = device.EnclosureLocation.Panel switch
                    {
                        Windows.Devices.Enumeration.Panel.Front => CameraPosition.Selfie,
                        Windows.Devices.Enumeration.Panel.Back => CameraPosition.Default,
                        _ => CameraPosition.Default
                    };
                }

                cameras.Add(new CameraInfo
                {
                    Id = device.Id,
                    Name = device.Name,
                    Position = position,
                    Index = i,
                    HasFlash = false, // TODO: Detect flash support
                    SupportsVideo = true,
                    SupportsPhoto = true
                });
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SkiaCameraWindows] Error enumerating cameras: {ex.Message}");
        }

        return cameras;
    }

    protected async Task<List<CaptureFormat>> GetAvailableCaptureFormatsPlatform()
    {
        var formats = new List<CaptureFormat>();

        try
        {
            var devices = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Devices.Enumeration.DeviceClass.VideoCapture);

            // Find current camera device or use default
            Windows.Devices.Enumeration.DeviceInformation currentDevice = null;

            // Manual camera selection
            if (Facing == CameraPosition.Manual && CameraIndex >= 0 && CameraIndex < devices.Count)
            {
                currentDevice = devices[CameraIndex];
                Debug.WriteLine($"[SkiaCameraWindows] Manual camera selection: Index {CameraIndex}, Device: {currentDevice.Name}");
            }
            else
            {
                // Automatic selection based on facing
                currentDevice = devices.FirstOrDefault(d =>
                    (Facing == CameraPosition.Selfie && d.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Front) ||
                    (Facing == CameraPosition.Default && d.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Back))
                    ?? devices.FirstOrDefault();
                Debug.WriteLine($"[SkiaCameraWindows] Automatic camera selection: Facing {Facing}, Device: {currentDevice?.Name ?? "None"}");
            }

            if (currentDevice != null)
            {
                var frameSourceGroups = await Windows.Media.Capture.Frames.MediaFrameSourceGroup.FindAllAsync();
                var selectedGroup = frameSourceGroups.FirstOrDefault(g =>
                    g.SourceInfos.Any(si => si.DeviceInformation?.Id == currentDevice.Id));

                if (selectedGroup != null)
                {
                    using var mediaCapture = new Windows.Media.Capture.MediaCapture();
                    var settings = new Windows.Media.Capture.MediaCaptureInitializationSettings
                    {
                        SourceGroup = selectedGroup,
                        SharingMode = Windows.Media.Capture.MediaCaptureSharingMode.SharedReadOnly,
                        StreamingCaptureMode = Windows.Media.Capture.StreamingCaptureMode.Video,
                        MemoryPreference = Windows.Media.Capture.MediaCaptureMemoryPreference.Cpu
                    };

                    await mediaCapture.InitializeAsync(settings);

                    var frameSource = mediaCapture.FrameSources.Values.FirstOrDefault(s =>
                        s.Info.MediaStreamType == Windows.Media.Capture.MediaStreamType.VideoRecord);

                    if (frameSource?.SupportedFormats != null)
                    {
                        // Get unique resolutions (remove duplicates from different pixel formats)
                        var uniqueResolutions = frameSource.SupportedFormats
                            .Where(f => f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0)
                            .GroupBy(f => new { f.VideoFormat.Width, f.VideoFormat.Height })
                            .Select(group => group.First())
                            .OrderByDescending(f => f.VideoFormat.Width * f.VideoFormat.Height)
                            .ToList();

                        Debug.WriteLine($"[SkiaCameraWindows] Found {uniqueResolutions.Count} unique video formats:");

                        for (int i = 0; i < uniqueResolutions.Count; i++)
                        {
                            var format = uniqueResolutions[i];
                            Debug.WriteLine($"  [{i}] {format.VideoFormat.Width}x{format.VideoFormat.Height}");

                            formats.Add(new CaptureFormat
                            {
                                Index = i,
                                Width = (int)format.VideoFormat.Width,
                                Height = (int)format.VideoFormat.Height,
                                FormatId = $"windows_{currentDevice.Id}_{i}"
                            });
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SkiaCameraWindows] Error getting capture formats: {ex.Message}");
        }

        return formats;
    }

    protected async Task<List<VideoFormat>> GetAvailableVideoFormatsPlatform()
    {
        var formats = new List<VideoFormat>();

        try
        {
            if (NativeControl is NativeCamera native)
            {
                // Get formats from the native camera's predefined formats method
                formats = native.GetPredefinedVideoFormats();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SkiaCameraWindows] Error getting video formats: {ex.Message}");
        }

        return formats;
    }


    /// <summary>
    /// Call on UI thread only. Called by CheckPermissions.
    /// </summary>
    /// <returns></returns>
    public async Task<bool> RequestPermissions()
    {
        var status = await Permissions.CheckStatusAsync<Permissions.Camera>();
        return status == PermissionStatus.Granted;
    }

    /// <summary>
    /// Request gallery/media write permissions so saving captures succeeds without later prompts.
    /// Call on UI thread only.
    /// </summary>
    public async Task<bool> RequestGalleryPermissions()
    {
        var status = await Permissions.CheckStatusAsync<Permissions.StorageWrite>();
        if (status != PermissionStatus.Granted)
        {
            status = await Permissions.RequestAsync<Permissions.StorageWrite>();
        }

        return status == PermissionStatus.Granted;
    }

    /// <summary>
    /// Mux pre-recorded and live video files using Windows Media Foundation APIs.
    /// NO FFmpeg - Windows native APIs only.
    /// </summary>
    private async Task<string> MuxVideosWindows(string preRecordedPath, string liveRecordingPath, string outputPath)
    {
        Debug.WriteLine($"[MuxVideosWindows] ========== MUXING WITH WINDOWS MEDIA FOUNDATION ==========");
        Debug.WriteLine($"[MuxVideosWindows] Pre-recording: {preRecordedPath} ({(File.Exists(preRecordedPath) ? new FileInfo(preRecordedPath).Length / 1024 : 0)} KB)");
        Debug.WriteLine($"[MuxVideosWindows] Live recording: {liveRecordingPath} ({(File.Exists(liveRecordingPath) ? new FileInfo(liveRecordingPath).Length / 1024 : 0)} KB)");
        Debug.WriteLine($"[MuxVideosWindows] Output: {outputPath}");

        global::Windows.Win32.Media.MediaFoundation.IMFSourceReader? reader1 = null;
        global::Windows.Win32.Media.MediaFoundation.IMFSourceReader? reader2 = null;
        global::Windows.Win32.Media.MediaFoundation.IMFSinkWriter? writer = null;

        try
        {
            // Create source readers for both input files
            unsafe
            {
                fixed (char* p1 = preRecordedPath)
                {
                    var hr = PInvoke.MFCreateSourceReaderFromURL(new PCWSTR(p1), null, out reader1);
                    if (hr.Failed)
                        throw new InvalidOperationException($"MFCreateSourceReaderFromURL failed for pre-rec: 0x{hr.Value:X8}");
                }

                fixed (char* p2 = liveRecordingPath)
                {
                    var hr = PInvoke.MFCreateSourceReaderFromURL(new PCWSTR(p2), null, out reader2);
                    if (hr.Failed)
                        throw new InvalidOperationException($"MFCreateSourceReaderFromURL 1 failed for live: 0x{hr.Value:X8}");
                }

                fixed (char* pOut = outputPath)
                {
                    var hr = PInvoke.MFCreateSinkWriterFromURL(new PCWSTR(pOut), null, null, out writer);
                    if (hr.Failed)
                        throw new InvalidOperationException($"MFCreateSinkWriterFromURL failed for output: 0x{hr.Value:X8}");
                }
            }

            // Configure sink writer based on first input file's media type
            reader1.GetCurrentMediaType(0xFFFFFFFC, out var inputMediaType); // MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC

            if (inputMediaType == null)
                throw new InvalidOperationException("Failed to get input media type");

            // Add output stream to sink writer using same media type
            writer.AddStream(inputMediaType, out var streamIndex);
            System.Runtime.InteropServices.Marshal.ReleaseComObject(inputMediaType);

            // Begin writing
            writer.BeginWriting();

            // Copy samples from first file (pre-recording)
            long lastTimestamp = await CopySamplesFromReader(reader1, writer, streamIndex, 0, "pre-rec");

            Debug.WriteLine($"[MuxVideosWindows] Pre-rec end timestamp: {lastTimestamp / 10000000.0:F2}s");

            // Copy samples from second file (live recording) with offset
            // Media Foundation resets timestamps to 0 in files, so we apply offset here during muxing
            await CopySamplesFromReader(reader2, writer, streamIndex, lastTimestamp, "live");

            // Finalize output
            writer.Finalize();

            Debug.WriteLine($"[MuxVideosWindows] Finalized output");

            if (File.Exists(outputPath))
            {
                var outputSize = new FileInfo(outputPath).Length;
                Debug.WriteLine($"[MuxVideosWindows] Output file created: {outputSize / 1024} KB ({outputSize} bytes)");
            }

            Debug.WriteLine($"[MuxVideosWindows] ========== MUXING COMPLETE ==========");

            return outputPath;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MuxVideosWindows] ERROR: {ex.Message}");
            Debug.WriteLine($"[MuxVideosWindows] Stack trace: {ex.StackTrace}");
            throw;
        }
        finally
        {
            // Clean up COM objects
            if (reader1 != null)
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(reader1);
            }
            if (reader2 != null)
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(reader2);
            }
            if (writer != null)
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(writer);
            }
        }
    }

    /// <summary>
    /// Platform interface for muxing videos. Delegates to Windows-specific MuxVideos() with MediaComposition and fallback.
    /// Note: Audio is already embedded in video files on Windows (handled by encoder).
    /// </summary>
    private async Task<string> MuxVideosInternal(string preRecordedPath, string liveRecordingPath, string outputPath)
    {
        return await MuxVideos(preRecordedPath, liveRecordingPath, outputPath);
    }

    /// <summary>
    /// Muxes two video files using Windows.Media.Editing.MediaComposition (WinRT API).
    /// This handles H.264 keyframe discontinuities automatically and uses lossless stream copy when possible.
    /// </summary>
    private async Task<string> MuxVideosWithMediaComposition(string preRecPath, string liveRecPath, string outputPath)
    {
        try
        {
            Debug.WriteLine($"[MediaComposition] Starting lossless concatenation");
            Debug.WriteLine($"  Pre-rec: {preRecPath}");
            Debug.WriteLine($"  Live: {liveRecPath}");
            Debug.WriteLine($"  Output: {outputPath}");

            // Ensure output file exists for GetFileFromPathAsync
            if (!File.Exists(outputPath))
            {
                await File.WriteAllBytesAsync(outputPath, Array.Empty<byte>());
            }

            // Load both video files as StorageFile
            var file1 = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(preRecPath);
            var file2 = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(liveRecPath);
            var outputFile = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(outputPath);

            // Create composition and add clips
            var composition = new global::Windows.Media.Editing.MediaComposition();
            composition.Clips.Add(await global::Windows.Media.Editing.MediaClip.CreateFromFileAsync(file1));
            composition.Clips.Add(await global::Windows.Media.Editing.MediaClip.CreateFromFileAsync(file2));

            Debug.WriteLine($"[MediaComposition] Added {composition.Clips.Count} clips to composition");

            // Create encoding profile (will attempt stream copy if compatible)
            var profile = global::Windows.Media.MediaProperties.MediaEncodingProfile.CreateMp4(
                global::Windows.Media.MediaProperties.VideoEncodingQuality.HD1080p);

            // Ensure H.264 + AAC (matches our encoder output)
            profile.Video.Subtype = "H264";
            profile.Audio.Subtype = "AAC";

            Debug.WriteLine($"[MediaComposition] Rendering to file (will use stream copy if possible)...");

            // Render composition to file (automatically uses stream copy if compatible, otherwise re-encodes)
            var result = await composition.RenderToFileAsync(outputFile, global::Windows.Media.Editing.MediaTrimmingPreference.Fast);

            Debug.WriteLine($"[MediaComposition] Concatenation successful!");

            // Verify output file exists and has content
            if (!File.Exists(outputPath))
            {
                throw new InvalidOperationException("Output file was not created");
            }

            var outputSize = new FileInfo(outputPath).Length;
            Debug.WriteLine($"[MediaComposition] Output file: {outputSize / 1024} KB");

            return outputPath;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MediaComposition] ERROR: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Muxes two video files with automatic fallback strategy.
    /// Tries MediaComposition first (handles H.264 keyframes properly), falls back to Media Foundation if needed.
    /// </summary>
    private async Task<string> MuxVideos(string preRecPath, string liveRecPath, string outputPath)
    {
        try
        {
            // Try MediaComposition first (handles H.264 keyframes properly, lossless)
            return await MuxVideosWithMediaComposition(preRecPath, liveRecPath, outputPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Muxing] MediaComposition failed, falling back to Media Foundation: {ex.Message}");

            // Fallback to Media Foundation (may have keyframe issues but works as last resort)
            return await MuxVideosWindows(preRecPath, liveRecPath, outputPath);
        }
    }

    /// <summary>
    /// Copies all video samples from an IMFSourceReader to an IMFSinkWriter.
    /// </summary>
    private async Task<long> CopySamplesFromReader(
        global::Windows.Win32.Media.MediaFoundation.IMFSourceReader reader,
        global::Windows.Win32.Media.MediaFoundation.IMFSinkWriter writer,
        uint streamIndex,
        long timestampOffset,
        string debugName)
    {
        int sampleCount = 0;
        long lastTimestamp = timestampOffset;

        while (true)
        {
            global::Windows.Win32.Media.MediaFoundation.IMFSample? sample = null;

            try
            {
                // Read next sample - using pointers for all output parameters
                uint actualStreamIndex = 0;
                uint streamFlags = 0;
                long timestamp = 0;

                unsafe
                {
                    global::Windows.Win32.Media.MediaFoundation.IMFSample_unmanaged* pSample = null;
                    reader.ReadSample(
                        0xFFFFFFFC, // MF_SOURCE_READER_FIRST_VIDEO_STREAM
                        0,          // No flags
                        &actualStreamIndex,
                        &streamFlags,
                        &timestamp,
                        &pSample
                    );

                    // Convert unmanaged pointer to managed interface
                    if (pSample != null)
                    {
                        sample = (global::Windows.Win32.Media.MediaFoundation.IMFSample)System.Runtime.InteropServices.Marshal.GetObjectForIUnknown(new IntPtr(pSample));
                    }
                }

                // Check if end of stream
                if ((streamFlags & 1) != 0 || sample == null) // MF_SOURCE_READERF_ENDOFSTREAM = 1
                {
                    break;
                }

                // Adjust timestamp
                long adjustedTimestamp = timestamp + timestampOffset;
                sample.SetSampleTime(adjustedTimestamp);

                // Get sample duration
                sample.GetSampleDuration(out var duration);
                lastTimestamp = adjustedTimestamp + duration;

                // Write sample to output
                writer.WriteSample(streamIndex, sample);

                sampleCount++;
            }
            finally
            {
                if (sample != null)
                {
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(sample);
                }
            }
        }

        await Task.CompletedTask;
        return lastTimestamp;
    }

    /// <summary>
    /// Stops the recording's microphone capture. Every way a recording ends goes through here: a capture left running
    /// keeps the microphone open and mixes its samples, with their own time base, into the next recordings.
    /// </summary>
    private async Task StopRecordingAudioCaptureAsync()
    {
        var capture = Interlocked.Exchange(ref _audioCapture, null);
        if (capture == null)
            return;

        try
        {
            capture.SampleAvailable -= OnAudioSampleAvailable;
            await capture.StopAsync();
            capture.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SkiaCamera.Windows] Audio stop error: {ex.Message}");
        }
    }

    /// <summary>
    /// The recording start in progress: a stop or abort that comes meanwhile waits for it.
    /// </summary>
    private Task _realtimeStart = Task.CompletedTask;

    private DateTime _recordingRequested; // when the app was told that this recording runs, the encoder starts later
    private TimeSpan _recordedFor;        // from there to the stop, without the pauses

    /// <summary>
    /// Called first by a stop: takes the length of the recording as the user made it, then lets a start still in progress
    /// finish before anything is torn down.
    /// </summary>
    private async Task WaitForRealtimeStart()
    {
        var paused = (_captureVideoEncoder as WindowsCaptureVideoEncoder)?.PausedSoFar ?? TimeSpan.Zero;
        _recordedFor = DateTime.Now - _recordingRequested - paused;
        await _realtimeStart;
    }

    private async Task StopRealtimeVideoProcessingInternal()
    {
        // a recording shorter than a second is discarded, as on Android; the time the encoder took to start counts as recorded
        var recorded = _captureVideoEncoder.IsPreRecordingMode ? _captureVideoEncoder.LiveRecordingDuration : _recordedFor;
        if (recorded < TimeSpan.FromSeconds(1))
        {
            await AbortRealtimeVideoProcessingInternal();
            return;
        }

        // Set busy while muxing - prevents user actions during file processing
        IsBusy = true;

        ICaptureVideoEncoder encoder = null;

        try
        {
            // CRITICAL: Stop frame capture timer FIRST before clearing encoder reference
            // This prevents race conditions where CaptureFrame is still executing
            _frameCaptureTimer?.Dispose();
            _frameCaptureTimer = null;

            // Give any in-flight CaptureFrame calls time to complete
            await Task.Delay(50);

            await StopRecordingAudioCaptureAsync();

            _useWindowsPreviewDrivenCapture = false;
            // Clear frame callback
            if (NativeControl is NativeCamera winCamCleanup)
            {
                winCamCleanup.PreviewCaptureSuccess = null;
            }

            await WaitForWindowsRecordingQueueAsync(dropPendingFrames: false);


            // Get local reference to encoder before clearing field to prevent disposal race
            encoder = _captureVideoEncoder;
            _captureVideoEncoder = null;


            // Stop mirroring recording frames to preview and detach event
            UseRecordingFramesForPreview = false;
            if (encoder is WindowsCaptureVideoEncoder _winEncPrev)
            {
                try
                {
                    _winEncPrev.PreviewAvailable -= _encoderPreviewInvalidateHandler;
                }
                catch
                {
                }
            }


            // Stop encoder and get result
            CapturedVideo capturedVideo = await encoder?.StopAsync();
            FinishRecordingReport(encoder);

            var nothingRecorded = false;
            if (encoder is WindowsCaptureVideoEncoder { IsPreRecordingMode: false, HasContent: false } && capturedVideo != null)
            {
                // stopped before the first frame was written: the encoder's file is not playable
                TryDeleteFile(capturedVideo.FilePath);
                if (!string.IsNullOrEmpty(_preRecordingFilePath) && File.Exists(_preRecordingFilePath))
                {
                    // the pre-recorded part is the whole clip
                    File.Move(_preRecordingFilePath, capturedVideo.FilePath, true);
                    capturedVideo.FileSizeBytes = new FileInfo(capturedVideo.FilePath).Length;
                    capturedVideo.Duration = _preRecordingDurationTracked;
                }
                else
                {
                    capturedVideo = null;
                    nothingRecorded = true;
                }
            }

            // iOS/Windows: Mux two files together (legacy approach)
            if (capturedVideo != null && !string.IsNullOrEmpty(_preRecordingFilePath) && File.Exists(_preRecordingFilePath))
            {
                Debug.WriteLine($"[StopRealtimeVideoProcessing] Muxing pre-recorded file with live recording");
                try
                {
                    // Save original live recording path before overwriting capturedVideo
                    string originalLiveRecordingPath = capturedVideo.FilePath;

                    // Mux pre-recorded file + live file into final output
                    string finalOutputPath = await MuxVideosAsync(_preRecordingFilePath, originalLiveRecordingPath);
                    if (!string.IsNullOrEmpty(finalOutputPath) && File.Exists(finalOutputPath))
                    {
                        // Update captured video to point to muxed file
                        var muxedInfo = new FileInfo(finalOutputPath);
                        capturedVideo = new CapturedVideo
                        {
                            FilePath = finalOutputPath,
                            FileSizeBytes = muxedInfo.Length,
                            Duration = capturedVideo.Duration,
                            Time = capturedVideo.Time
                        };

                        // Delete temp live recording file (NOT the muxed file!)
                        try { File.Delete(originalLiveRecordingPath); } catch { }

                        Debug.WriteLine($"[StopRealtimeVideoProcessing] Muxing successful: {finalOutputPath}");
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[StopRealtimeVideoProcessing] Muxing failed: {ex.Message}. Using live recording only.");
                }
                finally
                {
                    ClearPreRecordingBuffer();
                }
            }
            else
            {
                ClearPreRecordingBuffer();
            }

            if (capturedVideo != null)
            {
                OnRecordingSuccess(capturedVideo);
            }
            else if (nothingRecorded)
            {
                RecordingFailed?.Invoke(this, new InvalidOperationException("The recording was stopped before its first frame was written"));
            }

            // Update state and notify success
            SetIsRecordingVideo(false);
            ResumeWindowsPreviewAfterStop();
            IsBusy = false; // Release busy state after successful muxing

            // Restart preview audio if still enabled
            if (State == HardwareState.On && (CaptureMode == CaptureModeType.Video && EnableAudioRecording || EnableAudioMonitoring))
            {
                StartPreviewAudioCapture();
            }
        }
        catch (Exception ex)
        {
            // Clean up on error
            _frameCaptureTimer?.Dispose();
            _frameCaptureTimer = null;
            _captureVideoEncoder = null;

            SetIsRecordingVideo(false);
            ResumeWindowsPreviewAfterStop();
            IsBusy = false; // Release busy state on error

            // Restart preview audio if still enabled
            if (State == HardwareState.On && (CaptureMode == CaptureModeType.Video && EnableAudioRecording || EnableAudioMonitoring))
            {
                StartPreviewAudioCapture();
            }

            // RecordingFailed is raised once, by the StopVideoRecording catch this rethrows to
            throw;
        }
        finally
        {
            // Clean up encoder after StopAsync completes
            encoder?.Dispose();
            StopGpuRecordingIfIdle();
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SkiaCamera.Windows] Cannot delete {path}: {ex.Message}");
        }
    }

    private async Task AbortRealtimeVideoProcessingInternal()
    {
        ICaptureVideoEncoder encoder = null;

        try
        {
            await StopRecordingAudioCaptureAsync();

            // CRITICAL: Stop frame capture timer FIRST before clearing encoder reference
            // This prevents race conditions where CaptureFrame is still executing
            _frameCaptureTimer?.Dispose();
            _frameCaptureTimer = null;

            // Give any in-flight CaptureFrame calls time to complete
            await Task.Delay(50);


            _useWindowsPreviewDrivenCapture = false;
            // Clear frame callback
            if (NativeControl is NativeCamera winCamCleanup)
            {
                winCamCleanup.PreviewCaptureSuccess = null;
            }

            await WaitForWindowsRecordingQueueAsync(dropPendingFrames: true);

            // Get local reference to encoder before clearing field to prevent disposal race
            encoder = _captureVideoEncoder;
            _captureVideoEncoder = null;


            // Stop mirroring recording frames to preview and detach event
            UseRecordingFramesForPreview = false;
            if (encoder is WindowsCaptureVideoEncoder _winEncPrev)
            {
                try
                {
                    _winEncPrev.PreviewAvailable -= _encoderPreviewInvalidateHandler;
                }
                catch
                {
                }
            }

            // Stop encoder
            await encoder?.AbortAsync();
            FinishRecordingReport(encoder);

            SetIsRecordingVideo(false);
            ResumeWindowsPreviewAfterStop();

            // Restart preview audio if still enabled
            if (State == HardwareState.On && (CaptureMode == CaptureModeType.Video && EnableAudioRecording || EnableAudioMonitoring))
            {
                StartPreviewAudioCapture();
            }
        }
        catch (Exception ex)
        {
            // Clean up on error
            _frameCaptureTimer?.Dispose();
            _frameCaptureTimer = null;
            _captureVideoEncoder = null;

            SetIsRecordingVideo(false);
            ResumeWindowsPreviewAfterStop();

            // Restart preview audio if still enabled
            if (State == HardwareState.On && (CaptureMode == CaptureModeType.Video && EnableAudioRecording || EnableAudioMonitoring))
            {
                StartPreviewAudioCapture();
            }

            //RecordingFailed?.Invoke(this, ex);
            throw;
        }
        finally
        {
            // Clean up encoder after StopAsync completes
            encoder?.Dispose();
            StopGpuRecordingIfIdle();
        }
    }

    private async Task StartRealtimeVideoProcessing()
    {
        // Stop preview audio - recording will take over with its own audio capture
        StopPreviewAudioCapture();
        ResetWindowsRecordingQueue();

        // The live preview keeps running until an encoder can feed it: mirroring the encoder output from here on froze
        // the preview for the whole encoder start (0.1-1.1 s, the hardware MFT's activation) while camera frames kept
        // arriving. The raster path switches to its mirror once the encoder is initialized; the GPU path never mirrors.
        UseRecordingFramesForPreview = false;

        // GPU path when possible (own device, display and GRContext on a recorder thread, never the UI's GRContext);
        // otherwise the raster path: composition on a background thread with a raster surface.
        var continuing = _captureVideoEncoder != null; // pre-recording turning into the live recording
        var report = BeginRecordingReport(continuing);
        var gpu = await PrepareGpuRecordingAsync(report);
        GRContext grContext = null;
        _captureVideoEncoder = gpu != null ? new WindowsCaptureVideoEncoder(gpu) : new WindowsCaptureVideoEncoder(grContext);

        // Set parent reference and pre-recording mode
        _captureVideoEncoder.ParentCamera = this;
        _captureVideoEncoder.IsPreRecordingMode = IsPreRecording;
        if (_captureVideoEncoder is WindowsCaptureVideoEncoder winEncoderInit)
        {
            winEncoderInit.AudioOnly = !EnableVideoRecording;
        }
        Debug.WriteLine($"[StartRealtimeVideoProcessing] Encoder initialized with IsPreRecordingMode={IsPreRecording}");

        // Generate output path
        // If pre-recording, use temp file for streaming encoded frames
        string outputPath;
        if (IsPreRecording)
        {
            // Use temp file path from InitializePreRecordingBuffer
            outputPath = _preRecordingFilePath;
            if (string.IsNullOrEmpty(outputPath))
            {
                Debug.WriteLine("[StartRealtimeVideoProcessing] ERROR: Pre-recording file path not initialized");
                return;
            }
            Debug.WriteLine($"[StartRealtimeVideoProcessing] Pre-recording to file: {outputPath}");
        }
        else
        {
            var documentsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            outputPath = Path.Combine(documentsPath, $"CaptureVideo_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
            Debug.WriteLine($"[StartRealtimeVideoProcessing] Recording to file: {outputPath}");
        }

        // CRITICAL: Set start time BEFORE initializing encoder to avoid losing initial frames!
        // Encoder initialization can take 1-2 seconds on Android, and we calculate PTS from this time
        _captureVideoStartTime = DateTime.Now;
        _capturePtsBaseTime = null;

        // Get current video format dimensions from native camera
        var currentFormat = NativeControl?.GetCurrentVideoFormat();
        var width = currentFormat?.Width ?? 1280;
        var height = currentFormat?.Height ?? 720;
        var fps = currentFormat?.FrameRate > 0 ? currentFormat.FrameRate : 30;

        // Initialize encoder with current settings (follow camera defaults)
        _diagEncWidth = width;
        _diagEncHeight = height;
        _diagBitrate = (long)Math.Max(1, width * height) * Math.Max(1, fps) * 4 / 10;
        SetSourceFrameDimensions(width, height);

        // CRITICAL: Initialize AudioGraph FIRST to get actual audio format for encoder configuration
        if (EnableAudioRecording && !_disposeRequested)
        {
            // Use AudioGraph for real-time mode (frame-by-frame control)
            _audioCapture = new AudioGraphCapture();
            _audioCapture.SampleAvailable += OnAudioSampleAvailable;
            bool audioStarted = await _audioCapture.StartAsync(AudioSampleRate, AudioChannels, AudioBitDepth, AudioDeviceIndex);

            // CRITICAL: Calculate audio timestamp offset immediately after audio capture starts
            // Audio timestamps are relative to when AudioGraphCapture started, but video timestamps
            // are relative to _captureVideoStartTime which was set BEFORE audio initialization.
            // This offset corrects for the delay so audio and video timestamps align.
            var audioStartTime = DateTime.Now;
            var audioTimestampOffset = audioStartTime - _captureVideoStartTime;

            if (audioStarted)
            {
                Debug.WriteLine($"[StartRealtimeVideoProcessing] AudioGraph capture started successfully");
                Debug.WriteLine($"[StartRealtimeVideoProcessing] AudioGraph actual format: {_audioCapture.SampleRate}Hz, {_audioCapture.Channels}ch");
                Debug.WriteLine($"[StartRealtimeVideoProcessing] Audio timestamp offset: {audioTimestampOffset.TotalMilliseconds:F1}ms");

                // Configure encoder with AudioGraph's ACTUAL audio parameters
                if (_captureVideoEncoder is WindowsCaptureVideoEncoder winEncoder)
                {
                    // AudioGraphCapture always converts to PCM16, so isFloat=false
                    winEncoder.SetAudioParameters(
                        _audioCapture.SampleRate,
                        _audioCapture.Channels,
                        isFloat: false  // AudioGraphCapture converts float32 to PCM16
                    );

                    // Set the audio timestamp offset to align audio with video time base
                    long offsetNs = (long)(audioTimestampOffset.TotalSeconds * 1_000_000_000);
                    winEncoder.SetAudioTimestampOffset(offsetNs);

                    // Apply codec selection if set
                    if (AudioCodecIndex >= 0)
                    {
                        var codecs = await GetAvailableAudioCodecsAsync();
                        if (AudioCodecIndex < codecs.Count)
                        {
                            var codecName = codecs[AudioCodecIndex];
                            winEncoder.SetAudioCodec(codecName);
                            Debug.WriteLine($"[SkiaCameraWindows] Selected Audio Codec: {codecName}");
                        }
                    }
                }
            }
            else
            {
                Debug.WriteLine($"[StartRealtimeVideoProcessing] AudioGraph capture failed to start - proceeding without audio");
                await StopRecordingAudioCaptureAsync();
            }
        }

        if (_disposeRequested)
        {
            // the camera was disposed meanwhile: what this start opened after that is closed here, nobody else will
            await StopRecordingAudioCaptureAsync();
            Interlocked.Exchange(ref _captureVideoEncoder, null)?.Dispose();
            StopGpuRecordingIfIdle();
            return;
        }

        await _captureVideoEncoder.InitializeAsync(outputPath, width, height, fps, EnableAudioRecording && _audioCapture != null);
        SetRealtimeRecordingFormat(width, height, fps);
        if (_captureVideoEncoder is WindowsCaptureVideoEncoder { IsGpu: true } gpuEncoder && report.VideoEncoder != gpuEncoder.VideoTransforms)
        {
            report.VideoEncoder = gpuEncoder.VideoTransforms;
            Super.Log($"[SkiaCamera] GPU recording {width}x{height}: {report.VideoEncoder}", Microsoft.Extensions.Logging.LogLevel.Information);
        }

        // Check if audio encoding was successfully initialized
        bool audioEncodingEnabled = (_captureVideoEncoder is WindowsCaptureVideoEncoder winEnc) && winEnc.IsAudioEncodingEnabled;

        if (EnableAudioRecording && !audioEncodingEnabled && _audioCapture != null)
        {
            Debug.WriteLine($"[StartRealtimeVideoProcessing] Audio encoding failed to initialize - cleaning up audio capture");
            await StopRecordingAudioCaptureAsync();
        }

        // CRITICAL: In pre-recording mode, do NOT call StartAsync during initialization
        // Pre-recording mode should just buffer frames in memory without starting file writing
        // StartAsync will be called later when transitioning to live recording
        if (!IsPreRecording)
        {
            await _captureVideoEncoder.StartAsync();
            Debug.WriteLine($"[StartRealtimeVideoProcessing] StartAsync called for live/normal recording");
        }
        else
        {
            Debug.WriteLine($"[StartRealtimeVideoProcessing] Skipping StartAsync - pre-recording mode will buffer frames in memory");
        }

        // Reset diagnostics
        _diagStartTime = DateTime.Now;
        _diagDroppedFrames = 0;
        _diagSubmittedFrames = 0;
        _diagLastSubmitMs = 0;
        ResetRecordingFps();
        _targetFps = fps;

        // Don't use preview-driven capture - use callback like Android
        _useWindowsPreviewDrivenCapture = false;

        // Set up progress reporting
        _captureVideoEncoder.ProgressReported += (sender, duration) =>
        {
            OnRecordingProgress(duration);
        };

        if (gpu != null)
        {
            // As on Android and iOS the preview shows the composed recording frame (ProcessFrame baked in, ProcessPreview
            // skipped): the recorder shares each frame with the UI through its mirror ring, no copy to the CPU. Camera
            // frames reach the recorder through the GPU ring; this callback only counts them.
            UseRecordingFramesForPreview = !Gpu.GpuDevices.TestLivePreviewWhileRecording;
            if (MirrorRecordingToPreview && UseRecordingFramesForPreview)
                gpu.MirrorFrame = () => SafeAction(() => UpdatePreview());
            if (NativeControl is NativeCamera gpuCam)
            {
                gpuCam.PreviewCaptureSuccess = _ =>
                {
                    CalculateCameraInputFps();
                    if (IsRecording || IsPreRecording)
                        Interlocked.Increment(ref _reportOffered);
                };
            }
            return;
        }

        // Use encoder's processed frames for preview — ProcessFrame overlay is already baked in,
        // so ProcessPreview can be skipped, eliminating duplicate GPU overlay work.
        UseRecordingFramesForPreview = true;

        // the raster recorder composes from CPU pixels: a GPU preview then also reads each frame back
        if (NativeControl is NativeCamera cpuCam)
            cpuCam.CpuFramesWanted = true;

        // Mirror encoder preview to on-screen display (like Apple implementation)
        if (MirrorRecordingToPreview && _captureVideoEncoder is WindowsCaptureVideoEncoder winEncPreview)
        {
            _encoderPreviewInvalidateHandler = (s, e) =>
            {
                try
                {
                    SafeAction(() => UpdatePreview());
                }
                catch
                {
                }
            };
            winEncPreview.PreviewAvailable += _encoderPreviewInvalidateHandler;
        }

        // Use PreviewCaptureSuccess callback like Android - encoder gets frames without stealing from preview
        if (NativeControl is NativeCamera winCam)
        {
            winCam.PreviewCaptureSuccess = (captured) =>
            {
                CalculateCameraInputFps();

                if ((!IsPreRecording && !IsRecording) || _captureVideoEncoder is not WindowsCaptureVideoEncoder)
                    return;

                Interlocked.Increment(ref _reportOffered);

                var srcImg = captured?.Image;
                if (srcImg == null)
                    return;

                captured.Image = null;
                var queuedFrame = new CapturedImage
                {
                    DeviceRotation = captured.DeviceRotation,
                    Image = srcImg,
                    Meta = captured.Meta,
                    Rotation = captured.Rotation,
                    Facing = captured.Facing,
                    Time = captured.Time,
                    Path = captured.Path
                };

                EnqueueWindowsRecordingFrame(queuedFrame);
            };
        }
    }

    /// <summary>
    /// Start video recording. Run this in background thread!
    /// Locks the device rotation for the entire recording session.
    /// Uses either native video recording or capture video flow depending on UseRealtimeVideoProcessing setting.
    /// 
    /// State machine logic:
    /// - If EnablePreRecording && !IsPreRecording: Start memory-only recording (pre-recording phase)
    /// - If IsPreRecording && !IsRecording: Prepend buffer and start file recording (normal phase)
    /// - Otherwise: Start normal file recording
    /// </summary>
    /// <returns>Async task</returns>
    public async Task StartVideoRecording()
    {
        if (IsBusy || IsRecording || Volatile.Read(ref _recordingWaits) != 0)
            return;

        if (IsPreRecording)
        {
            // going live while the pre-recording is still starting: its encoder must be complete before it is replaced
            await _realtimeStart;
            if (IsBusy || IsRecording || !IsPreRecording)
                return;
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _realtimeStart = start.Task;
        _recordingRequested = DateTime.Now;
        try
        {
            await TrackRecordingStart(StartVideoRecordingCore);
        }
        finally
        {
            start.SetResult();
        }
    }

    private async Task StartVideoRecordingCore()
    {
        // Handle audio-only recording (EnableVideoRecording=false):
        // Use the normal video encoder path - it handles audio via AudioEncoderNative.dll.
        // Video H.264 stream is configured but no frames are fed; the resulting MP4 contains audio only.
        if (!EnableVideoRecording)
        {
            if (!EnableAudioRecording)
                throw new InvalidOperationException("EnableAudioRecording must be true when EnableVideoRecording is false");

            Debug.WriteLine("[StartVideoRecording] Audio-only mode: using video encoder without video frames");
            SetIsRecordingVideo(true);
            await StartRealtimeVideoProcessing();
            return;
        }

        if (!await WaitForPendingRestart())
            return;

        Debug.WriteLine($"[StartVideoRecording] IsMainThread {MainThread.IsMainThread}, IsPreRecording={IsPreRecording}, IsRecording={IsRecording}");

        try
        {
            ThrowIfMockSource();

            // State 1 -> State 2: If pre-recording enabled and not yet in pre-recording phase, start memory-only recording
            if (EnablePreRecording && !IsPreRecording && !IsRecording)
            {
                Debug.WriteLine("[StartVideoRecording] Transitioning to IsPreRecording (memory-only recording)");
                SetIsPreRecording(true);
                InitializePreRecordingBuffer();

                // Lock the current device rotation for the entire recording session
                RecordingLockedRotation = DeviceRotation;
                Debug.WriteLine($"[StartVideoRecording] Locked rotation at {RecordingLockedRotation}�");

                // Start recording in memory-only mode
                if (UseRealtimeVideoProcessing && ProcessFrame != null)
                {
                    await StartRealtimeVideoProcessing();
                }
                else
                {
                    await StartNativeVideoRecording();
                }
            }
            // State 2 -> State 3: If in pre-recording phase, transition to file recording with muxing
            else if (IsPreRecording && !IsRecording)
            {
                Debug.WriteLine("[StartVideoRecording] Transitioning from IsPreRecording to IsRecording (file recording with mux)");

                // CRITICAL ANDROID FIX: Single-file approach - reuse existing encoder!
                // Encoder was already initialized and warmed up during pre-recording phase
                // Just call StartAsync() to write buffer + continue with live frames in same muxer session

                // iOS: Create new encoder FIRST, swap atomically, THEN stop old one (prevents frame loss)
                ICaptureVideoEncoder oldEncoder = null;
                if (_captureVideoEncoder != null)
                {
                    Debug.WriteLine("[StartVideoRecording] Preparing to transition encoders without frame loss");

                    // Keep reference to old encoder
                    oldEncoder = _captureVideoEncoder;
                    Debug.WriteLine("[StartVideoRecording] Old encoder captured for transition");
                }

                // CRITICAL: Stop and dispose old audio capture before creating new encoder
                // StartRealtimeVideoProcessing() will create a BRAND NEW AudioGraphCapture instance
                if (_audioCapture != null)
                {
                    Debug.WriteLine("[StartVideoRecording] Stopping old audio capture for encoder swap");
                    await StopRecordingAudioCaptureAsync();
                    Debug.WriteLine("[StartVideoRecording] Old audio capture disposed");
                }

                // Update state flags BEFORE creating new encoder
                SetIsPreRecording(false);
                SetIsRecordingVideo(true);
                RecordingLockedRotation = DeviceRotation;
                Debug.WriteLine($"[StartVideoRecording] Locked rotation at {RecordingLockedRotation}°");

                if (UseRealtimeVideoProcessing && ProcessFrame != null)
                {
                    // Create new encoder - this ATOMICALLY swaps _captureVideoEncoder to the new instance
                    // StartRealtimeVideoProcessing() will create NEW AudioGraphCapture and subscribe to it
                    await StartRealtimeVideoProcessing();
                    Debug.WriteLine("[StartVideoRecording] New encoder created with fresh audio capture");

                    // NOTE: Pre-recording offset will be set AFTER stopping old encoder and getting correct duration
                }

                // NOW stop the old encoder (frames already going to new encoder, zero frame loss)
                if (oldEncoder != null)
                {
                    Debug.WriteLine("[StartVideoRecording] Stopping old pre-recording encoder to finalize file");

                    try
                    {
                        var preRecResult = await oldEncoder.StopAsync();
                        Debug.WriteLine("[StartVideoRecording] Pre-recording encoder stopped and file finalized");

                        if (preRecResult != null && !string.IsNullOrEmpty(preRecResult.FilePath))
                        {
                            _preRecordingFilePath = preRecResult.FilePath;

                            // CRITICAL: Use corrected duration from StopAsync result, NOT the wall-clock duration captured earlier
                            _preRecordingDurationTracked = preRecResult.Duration;
                            Debug.WriteLine($"[StartVideoRecording] Captured pre-recording file: {_preRecordingFilePath}");
                            Debug.WriteLine($"[StartVideoRecording] Captured pre-recording duration (corrected): {_preRecordingDurationTracked.TotalSeconds:F2}s");

                            // CRITICAL: Set pre-recording duration offset on NEW encoder with CORRECTED duration
                            if (_preRecordingDurationTracked > TimeSpan.Zero && _captureVideoEncoder != null)
                            {
                                // Platform-specific: set offset on encoder

                                if (_captureVideoEncoder is WindowsCaptureVideoEncoder winEncoder)
                                {
                                    winEncoder.SetPreRecordingDuration(_preRecordingDurationTracked);
                                    Debug.WriteLine($"[StartVideoRecording] Set pre-recording offset on new Windows encoder: {_preRecordingDurationTracked.TotalSeconds:F2}s");
                                }

                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[StartVideoRecording] Error stopping pre-recording encoder: {ex.Message}");
                    }

                    oldEncoder?.Dispose();
                    oldEncoder = null;
                    Debug.WriteLine("[StartVideoRecording] Old encoder disposed");
                }
                else
                {
                    await StartNativeVideoRecording();
                    Debug.WriteLine("[StartVideoRecording] Native recording started for live recording");
                }

            }
            // Normal recording (no pre-recording)
            else if (!IsRecording)
            {
                Debug.WriteLine("[StartVideoRecording] Starting normal recording (no pre-recording)");
                SetIsRecordingVideo(true);

                // Lock the current device rotation for the entire recording session
                RecordingLockedRotation = DeviceRotation;
                Debug.WriteLine($"[StartVideoRecording] Locked rotation at {RecordingLockedRotation}�");

                if (UseRealtimeVideoProcessing && ProcessFrame != null)
                {
                    await StartRealtimeVideoProcessing();
                }
                else
                {
                    await StartNativeVideoRecording();
                }
            }
        }
        catch (Exception ex)
        {
            SetIsRecordingVideo(false);
            SetIsPreRecording(false);
            RecordingLockedRotation = -1; // Reset on error
            ClearPreRecordingBuffer();
            await StopRecordingAudioCaptureAsync();
            Interlocked.Exchange(ref _captureVideoEncoder, null)?.Dispose(); // a failed start leaves no encoder (and no GPU recorder) behind
            StopGpuRecordingIfIdle();
            RecordingFailed?.Invoke(this, ex);
            throw;
        }
    }

    private void OnAudioSampleAvailable(object sender, AudioSample sample)
    {
        var useSample = OnAudioSampleAvailable(sample);

        WriteAudioSample(useSample);
    }

    public virtual void WriteAudioSample(AudioSample sample)
    {
        _captureVideoEncoder?.WriteAudio(sample);
    }

    #region Preview Audio Capture

    private void OnPreviewAudioSampleAvailable(object sender, AudioSample sample)
    {
        // Keep preview capture alive for warm-up, but only surface samples when monitoring is enabled.
        OnPreviewAudioSampleAvailable(sample);
    }

    private SemaphoreSlim _audioSemaphore = new(1, 1);

    public override void OnDisposing()
    {
        _audioSemaphore?.Dispose();
        _audioSemaphore = null;

        (NativeControl as NativeCamera)?.DisarmRecordingRing();
        Interlocked.Exchange(ref _gpuRecorder, null)?.Dispose();
        Interlocked.Exchange(ref _gpuRing, null)?.Dispose();
        ReleaseGpuMirrorView(); // GL names are only deleted when the UI's context is current
    }


    private readonly object _previewAudioLock = new();
    private int _previewAudioToken; // changes with every start and stop: a start in flight sees that it is stale

    partial void StartPreviewAudioCapture()
    {
        // Start audio capture if either recording audio or audio monitoring is enabled
        if (_previewAudioCapture != null || (!EnableAudioRecording && !EnableAudioMonitoring))
            return;

        var token = Interlocked.Increment(ref _previewAudioToken);

        Task.Run(async () =>
        {
            var semaphore = _audioSemaphore;
            if (semaphore == null)
                return;

            try
            {
                await semaphore.WaitAsync(); // queue behind a start in flight: that one is stale now
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            AudioGraphCapture capture = null;
            try
            {
                if (token != Volatile.Read(ref _previewAudioToken))
                    return; // stopped or superseded before it began

                capture = new AudioGraphCapture();
                capture.SampleAvailable += OnPreviewAudioSampleAvailable;
                var started = await capture.StartAsync(AudioSampleRate, AudioChannels, AudioBitDepth, AudioDeviceIndex);
                if (!started)
                    Debug.WriteLine("[SkiaCamera.Windows] Preview audio capture failed to start");

                lock (_previewAudioLock)
                {
                    if (started && token == _previewAudioToken)
                    {
                        _previewAudioCapture = capture;
                        capture = null; // in use
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SkiaCamera.Windows] Preview audio capture error: {ex.Message}");
            }
            finally
            {
                if (capture != null)
                {
                    // failed, or stopped while starting
                    capture.SampleAvailable -= OnPreviewAudioSampleAvailable;
                    capture.Dispose();
                }

                try
                {
                    semaphore.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        });
    }

    partial void StopPreviewAudioCapture()
    {
        IAudioCapture kill;
        lock (_previewAudioLock)
        {
            _previewAudioToken++;
            kill = _previewAudioCapture;
            _previewAudioCapture = null;
        }

        if (kill == null)
            return;

        try
        {
            kill.SampleAvailable -= OnPreviewAudioSampleAvailable;
            _ = kill.StopAsync().ContinueWith(_ =>
            {
                kill.Dispose();
            });

            Debug.WriteLine("[SkiaCamera.Windows] Preview audio capture stopped");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SkiaCamera.Windows] Error stopping preview audio: {ex.Message}");
        }
    }

    #endregion

    #region AUDIO-ONLY RECORDING

    private IAudioCapture _audioOnlyCapture;

    private async partial Task SetRecordingPausedPlatform(bool paused)
    {
        // pressed while the recording is still starting: its encoder can take the pause only once it runs
        var pressed = DateTime.Now;
        await _realtimeStart;
        if (!IsRecording)
            return;

        if (_captureVideoEncoder is WindowsCaptureVideoEncoder encoder)
        {
            // the time base of the recording frames and of the audio: elapsed since the capture start
            var time = pressed - _captureVideoStartTime;
            if (paused)
                encoder.Pause(time);
            else
                encoder.Resume(time);
        }
        else if (NativeControl is NativeCamera native)
        {
            await native.SetRecordingPausedAsync(paused);
        }
    }

    private partial void CreateAudioOnlyEncoder(out IAudioOnlyEncoder encoder)
    {
        // Windows uses the video encoder path for audio-only recording (no dedicated encoder needed)
        encoder = null;
    }

    private partial void StartAudioOnlyCapture(int sampleRate, int channels, out Task task)
    {
        var tcs = new TaskCompletionSource<bool>();
        task = tcs.Task;

        Task.Run(async () =>
        {
            try
            {
                // Stop preview audio capture first
                StopPreviewAudioCapture();

                _audioOnlyCapture = new AudioGraphCapture();
                _audioOnlyCapture.SampleAvailable += OnAudioOnlySampleAvailable;
                var started = await _audioOnlyCapture.StartAsync(sampleRate, channels, AudioBitDepth, AudioDeviceIndex);
                if (started)
                {
                    Debug.WriteLine($"[SkiaCamera.Windows] Audio-only capture started: {_audioOnlyCapture.SampleRate}Hz, {_audioOnlyCapture.Channels}ch");
                }
                else
                {
                    Debug.WriteLine("[SkiaCamera.Windows] Audio-only capture failed to start");
                    _audioOnlyCapture.SampleAvailable -= OnAudioOnlySampleAvailable;
                    _audioOnlyCapture.Dispose();
                    _audioOnlyCapture = null;
                }
                tcs.TrySetResult(started);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SkiaCamera.Windows] Audio-only capture error: {ex.Message}");
                tcs.TrySetException(ex);
            }
        });
    }

    private partial void StopAudioOnlyCapture(out Task task)
    {
        var tcs = new TaskCompletionSource<bool>();
        task = tcs.Task;

        if (_audioOnlyCapture == null)
        {
            tcs.TrySetResult(true);
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                _audioOnlyCapture.SampleAvailable -= OnAudioOnlySampleAvailable;
                await _audioOnlyCapture.StopAsync();
                _audioOnlyCapture.Dispose();
                _audioOnlyCapture = null;
                Debug.WriteLine("[SkiaCamera.Windows] Audio-only capture stopped");
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SkiaCamera.Windows] Error stopping audio-only capture: {ex.Message}");
                tcs.TrySetException(ex);
            }
        });
    }

    #endregion

    #region ML Frame Helper

    private partial bool TryGetRgbaCore(SKImage? rawImage, int targetWidth, int targetHeight, byte[] outputBuffer,
        int outputRotation, float cropRatio)
    {
        if (rawImage == null)
            return false;

        int required = targetWidth * targetHeight * 4;
        if (outputBuffer == null || outputBuffer.Length < required)
            return false;

        // a frame of the GPU preview: its scaled copy was prepared by the video processor on the camera thread
        if (NativeControl is NativeCamera gpuCamera &&
            gpuCamera.TryGetGpuRgba(rawImage, targetWidth, targetHeight, outputRotation, cropRatio, outputBuffer))
            return true;

        var info = new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul);

        // Try GPU-backed surface using encoder's GRContext. A GPU frame is a texture of the context it is used on: the UI's
        // (preview, in the paint) or the GPU recorder's (recording, on its thread): scale it there, read back the result
        GRContext grContext = null;
        if (rawImage.IsTextureBacked)
            grContext = _gpuRecorder is { IsRecorderThread: true } recorder ? recorder.Context : Superview?.GetGRContext();
        else if (_captureVideoEncoder is WindowsCaptureVideoEncoder winEnc)
            grContext = winEnc.Context;

        SKSurface surface = grContext != null
            ? SKSurface.Create(grContext, false, info)
            : SKSurface.Create(info);

        if (surface == null)
            return false;

        try
        {
            using var paint = new SKPaint();
            var sampling = SkiaSamplingOptions.GetSamplingOptions(FilterQuality.Low);
            GetDrawSizeForOutputRotation(targetWidth, targetHeight, outputRotation, out int drawWidth, out int drawHeight);
            var src = GetCenterCropSourceRect(rawImage.Width, rawImage.Height, drawWidth, drawHeight, cropRatio);
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.Save();
            ApplyCanvasOutputRotation(surface.Canvas, targetWidth, targetHeight, outputRotation);
            surface.Canvas.DrawImage(rawImage, src, new SKRect(0, 0, drawWidth, drawHeight), sampling, paint);
            surface.Canvas.Restore();
            surface.Canvas.Flush();
            using var snapshot = surface.Snapshot();
            if (snapshot == null)
                return false;

            var handle = System.Runtime.InteropServices.GCHandle.Alloc(outputBuffer, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                return snapshot.ReadPixels(info, handle.AddrOfPinnedObject(), targetWidth * 4, 0, 0);
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            surface.Dispose();
        }
    }

    #endregion
}

