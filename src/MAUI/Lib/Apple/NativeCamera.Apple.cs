#if IOS || MACCATALYST
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AppoMobi.Specials;
using AVFoundation;
using CoreFoundation;
using CoreGraphics;
using CoreImage;
using CoreMedia;
using CoreVideo;
using DrawnUi.Controls;
using Foundation;
using ImageIO;
using IOSurface;
using Metal;
using Microsoft.Maui.Controls.Compatibility;
using Microsoft.Maui.Media;
using CoreLocation;
using Photos;
using SkiaSharp;
using SkiaSharp.Views.iOS;
using UIKit;
using static AVFoundation.AVMetadataIdentifiers;

namespace DrawnUi.Camera;


public partial class NativeCamera : NSObject, IDisposable, INativeCamera, INotifyPropertyChanged, IAVCaptureVideoDataOutputSampleBufferDelegate, IAVCaptureFileOutputRecordingDelegate, IAudioCapture, IAVCaptureAudioDataOutputSampleBufferDelegate, IAVCaptureMetadataOutputObjectsDelegate
{
    string _lastError;
    public string LastError
    {
        get => _lastError;
        set
        {
            if (_lastError != value)
            {
                _lastError = value;
                Super.Log($"[NativeCamera] {value}");
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Stop video recording if active
            if (_isRecordingVideo)
            {
                try
                {
                    _movieFileOutput?.StopRecording();
                }
                catch { }
                _isRecordingVideo = false;
            }

            _progressTimer?.Invalidate();
            _progressTimer = null;

            CleanupMovieFileOutput();

            // AVFoundation teardown blocks the calling thread: Stop() joins the frame-processing
            // thread and calls _session.StopRunning(), then the session/inputs/outputs are disposed.
            // On page pop Dispose runs on the MAIN thread, so this froze the exit animation for a
            // couple of seconds (a sliver of the outgoing page stuck on screen). Apple allows
            // StopRunning/Dispose off the main queue, so offload the heavy native teardown.
            var session = _session;
            var videoDataOutput = _videoDataOutput;
            var photoOutput = _photoOutput;
            var deviceInput = _deviceInput;
            var videoDataOutputQueue = _videoDataOutputQueue;
            var metadataOutput = _metadataOutput;
            var metadataOutputQueue = _metadataOutputQueue;
            Task.Run(() =>
            {
                try
                {
                    Stop();
                    session?.Dispose();
                    videoDataOutput?.Dispose();
                    photoOutput?.Dispose();
                    deviceInput?.Dispose();
                    videoDataOutputQueue?.Dispose();
                    metadataOutput?.Dispose();
                    metadataOutputQueue?.Dispose();
                }
                catch (Exception e)
                {
                    Console.WriteLine(e);
                }
            });

            _kill?.Dispose();

            if (_runtimeErrorObserver != null)
            {
                NSNotificationCenter.DefaultCenter.RemoveObserver(_runtimeErrorObserver);
                _runtimeErrorObserver = null;
            }

            // Clean up Metal scaler
            DisposeMetalScaler();

            // Clean up preview texture cache
            _previewTexture = null;
            _previewTextureCache?.Dispose();
            _previewTextureCache = null;

            // Clean up snapshot buffer pool
            CleanupSnapshotBufferPool();

            // Clean up pixel buffer pool
            CleanupPixelBufferPool();

            // Clear callback
            lock (_lockFullResCallback)
            {
                _fullResFrameCallback = null;
            }
        }

        base.Dispose(disposing);

        GC.SuppressFinalize(this);
    }

    protected readonly SkiaCamera FormsControl;
    private AVCaptureSession _session;
    private AVCaptureVideoDataOutput _videoDataOutput;
    private AVCaptureAudioDataOutput _audioDataOutput;
    private AVCapturePhotoOutput _photoOutput;

    /// <summary>The photo size chosen with the active format (one of <see cref="PhotoSizes"/>), applied per shot.</summary>
    private CMVideoDimensions _photoDims;
    private AVCaptureDeviceInput _deviceInput;

    /// <summary>KVO on the active device's adjustingExposure, mirrored into FormsControl.IsAdjustingExposure.</summary>
    private IDisposable _exposureObserver;
    private AVCaptureDeviceInput _audioInput;
    private DispatchQueue _videoDataOutputQueue;
    private DispatchQueue _audioDataOutputQueue;

    // Code detection (FormsControl.CodeDetection): created on first use, re-added by every SetupHardware
    private AVCaptureMetadataOutput _metadataOutput;
    private DispatchQueue _metadataOutputQueue;
    private volatile bool _codesReported; // last CodesDetected raise was non-empty
    private CameraProcessorState _state = CameraProcessorState.None;
    private bool _flashSupported;
    private bool _isCapturingStill;
    private PhotoCaptureDelegate _pendingPhoto;
    private bool _isRecordingVideo;
    private AVCaptureMovieFileOutput _movieFileOutput;
    private NSUrl _currentVideoUrl;
    private DateTime _recordingStartTime;
    private NSTimer _progressTimer;
    private bool _recordAudio = false; // Default to silent video
    private double _zoomScale = 1.0;
    private readonly object _lockPreview = new();
    private CapturedImage _preview;
    bool _cameraUnitInitialized;
    FlashMode _flashMode = FlashMode.Off;
    CaptureFlashMode _captureFlashMode = CaptureFlashMode.Auto;

    // Frame processing throttling - only prevent concurrent processing
    private volatile bool _isProcessingFrame = false;
    private int _skippedFrameCount = 0;
    private int _processedFrameCount = 0;

    // Raw frame arrival diagnostics (counts ALL frames before filtering)
    private long _rawFrameCount = 0;
    private long _rawFrameLastReportTime = 0;
    private double _rawFrameFps = 0;

    /// <summary>
    /// Raw camera frame delivery rate (all frames before any filtering/processing)
    /// </summary>
    public double RawCameraFps => _rawFrameFps;

    // Raw frame data for lazy SKImage creation - fixed memory leak version
    private readonly object _lockRawFrame = new();
    private RawFrameData _latestRawFrame;

    // Pool RawFrameData to avoid GC allocations every frame
    private readonly System.Collections.Concurrent.ConcurrentQueue<RawFrameData> _rawFrameDataPool = new();

    // Recording frame data
    private readonly object _lockRecordingFrame = new();
    private RawFrameData _latestRecordingFrame;
    private readonly System.Collections.Concurrent.ConcurrentQueue<RawFrameData> _recordingFrameDataPool = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _recordingPixelBufferPool = new();

    // Preview scaling for smooth performance in Video mode
    private int _previewMaxWidth = 960;  // Max preview resolution for smooth performance
    private int _previewMaxHeight = 540;

    // Metal-based scaling (zero ObjC allocation per frame)
    private MetalPreviewScaler _metalScaler;

    // Snapshot buffer pool — eliminates per-frame LOH allocation from SKSurface.Snapshot().
    // Pinned byte[] buffers are reused across frames; the SKImage release delegate returns them to the pool.
    private readonly System.Collections.Concurrent.ConcurrentQueue<SnapshotBuffer> _snapshotBufferPool = new();
    private int _outstandingSnapshotRefs;

    private sealed class SnapshotBuffer
    {
        public byte[] Data;
        public System.Runtime.InteropServices.GCHandle Pin;
        public IntPtr Address;
        public int Size;
        public System.Collections.Concurrent.ConcurrentQueue<SnapshotBuffer> Pool;

        public static SnapshotBuffer Create(int size, System.Collections.Concurrent.ConcurrentQueue<SnapshotBuffer> pool)
        {
            var buf = new SnapshotBuffer
            {
                Data = new byte[size],
                Size = size,
                Pool = pool
            };
            buf.Pin = System.Runtime.InteropServices.GCHandle.Alloc(buf.Data, System.Runtime.InteropServices.GCHandleType.Pinned);
            buf.Address = buf.Pin.AddrOfPinnedObject();
            return buf;
        }

        public void Free()
        {
            if (Pin.IsAllocated) Pin.Free();
            Data = null;
            Pool = null;
        }
    }

    private SnapshotBuffer AcquireSnapshotBuffer(int requiredSize)
    {
        int attempts = 0;
        while (_snapshotBufferPool.TryDequeue(out var buffer))
        {
            if (buffer.Size == requiredSize)
                return buffer;

            // Wrong size — free and try next (resolution changed)
            Interlocked.Decrement(ref _outstandingSnapshotRefs);
            buffer.Free();
            if (++attempts > 3) break;
        }

        // Pool miss — allocate new pinned buffer (LOH, but allocated once and reused)
        Interlocked.Increment(ref _outstandingSnapshotRefs);
        return SnapshotBuffer.Create(requiredSize, _snapshotBufferPool);
    }

    /// <summary>
    /// Called by Skia when an SKImage wrapping a pooled buffer is disposed.
    /// Returns the buffer to the pool for reuse on the next frame.
    /// </summary>
    private void OnSnapshotBufferReleased(IntPtr addr, object ctx)
    {
        if (ctx is SnapshotBuffer buffer && buffer.Pool != null)
        {
            buffer.Pool.Enqueue(buffer);
        }
    }

    private void CleanupSnapshotBufferPool()
    {
        while (_snapshotBufferPool.TryDequeue(out var buffer))
        {
            buffer.Free();
        }
    }

    // PixelBuffer: pre-pinned byte[] for Metal texture readback.
    // Pin is held for the buffer's lifetime — no per-frame GCHandle.Alloc/Free needed.
    private sealed class PixelBuffer
    {
        public byte[] Data;
        public System.Runtime.InteropServices.GCHandle Pin;
        public IntPtr Address;
        public int Size;

        public static PixelBuffer Create(int size)
        {
            var buf = new PixelBuffer
            {
                Data = new byte[size],
                Size = size
            };
            buf.Pin = System.Runtime.InteropServices.GCHandle.Alloc(buf.Data, System.Runtime.InteropServices.GCHandleType.Pinned);
            buf.Address = buf.Pin.AddrOfPinnedObject();
            return buf;
        }

        public void Free()
        {
            if (Pin.IsAllocated) Pin.Free();
            Data = null;
        }
    }

    private PixelBuffer AcquirePixelBuffer(int requiredSize)
    {
        while (_pixelBufferPool.TryDequeue(out var buffer))
        {
            if (buffer.Size == requiredSize)
                return buffer;

            // Wrong size — free and discard (resolution changed)
            buffer.Free();
        }

        // Pool miss — allocate new pinned buffer (LOH, but reused once warmed up)
        return PixelBuffer.Create(requiredSize);
    }

    private void ReturnPixelBuffer(PixelBuffer buffer)
    {
        if (buffer == null) return;

        // Cap pool to prevent unbounded growth
        if (_pixelBufferPool.Count >= MaxPixelBuffers)
        {
            buffer.Free();
            return;
        }
        _pixelBufferPool.Enqueue(buffer);
    }

    private void CleanupPixelBufferPool()
    {
        while (_pixelBufferPool.TryDequeue(out var buffer))
        {
            buffer.Free();
        }
    }

    /// <summary>
    /// Rotates raw pixel data and returns an SKImage wrapping a pooled pinned buffer.
    /// The surface is created per-call backed by the pooled buffer — NO Snapshot() copy needed.
    /// When the returned SKImage is disposed, the release delegate returns the buffer to the pool.
    /// This overload accepts a pre-pinned pixel address (hot path — no GCHandle overhead).
    /// </summary>
    private SKImage RotateIntoPooledImage(
        IntPtr pixelAddress, int width, int height, int bytesPerRow,
        double rotation, bool flip)
    {
        // Determine output dimensions (rotation swaps width/height for 90/270)
        int outW, outH;
        var intRotation = (int)rotation;
        if (intRotation == 90 || intRotation == 270)
        {
            outW = height;
            outH = width;
        }
        else
        {
            outW = width;
            outH = height;
        }

        var outInfo = new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
        int outRowBytes = outW * 4;
        int outDataSize = outH * outRowBytes;

        // Acquire a pooled pinned buffer — eliminates the per-frame LOH allocation from Snapshot()
        var snapshotBuffer = AcquireSnapshotBuffer(outDataSize);

        // Create a temporary surface that draws directly into the pooled buffer (no intermediate allocation)
        using var surface = SKSurface.Create(outInfo, snapshotBuffer.Address, outRowBytes);
        if (surface == null)
        {
            _snapshotBufferPool.Enqueue(snapshotBuffer);
            return null;
        }

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        // Wrap pre-pinned pixel data as SKImage (no copy, no GCHandle — address already stable)
        var srcInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var rawImage = SKImage.FromPixels(srcInfo, pixelAddress, bytesPerRow);

        // Apply rotation + optional flip directly onto the canvas
        canvas.Save();
        switch (intRotation)
        {
            case 90:
                canvas.Translate(outW, 0);
                canvas.RotateDegrees(90);
                if (flip)
                {
                    canvas.Scale(1, -1);
                    canvas.Translate(0, -height);
                }
                break;

            case 180:
                canvas.Translate(outW / 2.0f, outH / 2.0f);
                canvas.RotateDegrees(180);
                if (flip)
                {
                    canvas.Scale(1, -1);
                }
                canvas.Translate(-width / 2.0f, -height / 2.0f);
                break;

            case 270:
                canvas.Translate(0, outH);
                canvas.RotateDegrees(270);
                if (flip)
                {
                    canvas.Scale(1, -1);
                    canvas.Translate(0, -height);
                }
                break;

            default:
                if (flip)
                {
                    canvas.Translate(0, outH);
                    canvas.Scale(1, -1);
                }
                break;
        }
        canvas.DrawImage(rawImage, 0, 0);
        canvas.Restore();

        // Flush ensures all raster drawing is committed to the buffer
        canvas.Flush();

        // Create SKImage wrapping the pooled buffer — zero copy from surface to image!
        // When the image is disposed, OnSnapshotBufferReleased returns the buffer to the pool.
        using var pixmap = new SKPixmap(outInfo, snapshotBuffer.Address, outRowBytes);
        return SKImage.FromPixels(pixmap, OnSnapshotBufferReleased, snapshotBuffer);
    }

    /// <summary>
    /// byte[] overload: pins the data temporarily and forwards to the IntPtr overload.
    /// Used by cold paths (GetPreviewImage/GetRecordingImage fallbacks).
    /// </summary>
    private SKImage RotateIntoPooledImage(
        byte[] pixelData, int width, int height, int bytesPerRow,
        double rotation, bool flip)
    {
        var gcHandle = System.Runtime.InteropServices.GCHandle.Alloc(pixelData, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            return RotateIntoPooledImage(gcHandle.AddrOfPinnedObject(), width, height, bytesPerRow, rotation, flip);
        }
        finally
        {
            gcHandle.Free();
        }
    }

    // ARTOFFOTO PATTERN: Metal texture cache - create texture ONCE, it auto-updates!
    // Camera writes to IOSurface pool, our texture view shows new frames automatically
    private CVMetalTextureCache _previewTextureCache;
    private IMTLTexture _previewTexture;  // Created ONCE, accessed from preview thread

    /// <summary>The camera buffer <see cref="_previewTexture"/> wraps; another one in a frame means wrap again (Mac only).</summary>
    private IntPtr _previewTextureBuffer;

    /// <summary>The wrapper of the current preview texture on a Mac; replaced wrappers go to <see cref="_retiredCvTextures"/>.</summary>
    private CVMetalTexture _previewCvTexture;

    /// <summary>
    /// Mac re-wrap bookkeeping. A replaced wrapper still backs the texture a preview dispatch may be reading, so it is
    /// released only once the GPU has completed every dispatch that could have used it: the preview thread takes a
    /// ticket under <see cref="_lockPreviewTexture"/> together with the texture, its dispatch signals
    /// <see cref="_gpuDoneEvent"/> with that ticket, and a wrapper retired at ticket N goes when the event reaches N.
    /// The list is preallocated: no allocation per frame.
    /// </summary>
    private readonly List<(CVMetalTexture Wrapper, ulong Fence)> _retiredCvTextures = new(16);
    private IMTLSharedEvent _gpuDoneEvent;
    private ulong _gpuTicket;

    /// <summary>Releases the retired wrappers the GPU is done with; camera thread.</summary>
    private void ReleaseRetiredCvTextures()
    {
        if (_retiredCvTextures.Count == 0)
            return;

        var done = _gpuDoneEvent?.SignaledValue ?? ulong.MaxValue;
        var released = false;
        for (int i = _retiredCvTextures.Count - 1; i >= 0; i--)
        {
            if (_retiredCvTextures[i].Fence <= done)
            {
                _retiredCvTextures[i].Wrapper.Dispose();
                _retiredCvTextures.RemoveAt(i);
                released = true;
            }
        }
        if (released)
            _previewTextureCache?.Flush(CVOptionFlags.None);
    }

    /// <summary>
    /// Running on a Mac (Mac Catalyst, or the iPhone app on an Apple silicon Mac): the camera there takes a wrapped buffer
    /// out of its pool, so the preview is wrapped again whenever a frame comes in another buffer. Elsewhere the single
    /// wrap stays, unchanged: an iPhone hands changing buffers too, and wrapping each one (1.10.9.13) crashed it.
    /// </summary>
    private static readonly bool RewrapOnBufferChange = IsRunningOnMac();

    static bool IsRunningOnMac()
    {
#if MACCATALYST
        return true;
#else
        try
        {
            return OperatingSystem.IsIOSVersionAtLeast(14) && NSProcessInfo.ProcessInfo.IsiOSApplicationOnMac;
        }
        catch
        {
            return false;
        }
#endif
    }

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreMedia.framework/CoreMedia")]
    static extern IntPtr CMSampleBufferGetImageBuffer(IntPtr sbuf);

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreVideo.framework/CoreVideo")]
    static extern IntPtr CVPixelBufferGetIOSurface(IntPtr buffer);

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/IOSurface.framework/IOSurface")]
    static extern uint IOSurfaceGetID(IntPtr surface);

    /// <summary>
    /// iPhone: the surfaces wrapped since the camera started, one texture each. After a start the camera can write into
    /// other surfaces before it settles on the first one: the preview and a recording follow the surface of the current
    /// frame. Under <see cref="_lockPreviewTexture"/>.
    /// </summary>
    private readonly List<(uint Surface, IMTLTexture Texture)> _surfaceTextures = new(MaxSurfaceTextures);
    private const int MaxSurfaceTextures = 8;
    private uint _previewTextureSurface;

    // frames since the camera started, counted up to LiveFrame: the first ones come before the exposure is set
    private int _framesSinceStart;

#if MACCATALYST

    private const int LiveFrame = 20; // a Mac camera opens nearly black and brightens over about 17 frames

#else

    private const int LiveFrame = 3;

#endif

    private long _framesResetAt;

    // when a picture of this start last came with its exposure still far off
    private long _underexposedAt;

    // photos follow a new exposure later than the preview: measured dark at 0 ms, right at 250 ms
    private const int PhotoFollowsExposureMs = 350;

    /// <summary>
    /// The camera reports On before its first picture, and a photo asked for in that moment fails ("Cannot Record").
    /// Waits for the first exposed picture, at most until 2 s after the start: a camera that sends no preview pictures
    /// must not delay its photos. False when the camera was stopped meanwhile. Call it before _isCapturingStill is set,
    /// no pictures are counted after that.
    /// </summary>
    private async Task<bool> WaitForLivePicture()
    {
        var generation = Volatile.Read(ref _lifecycleGeneration);

        while (true)
        {
            // a stop the app asked for ends the wait; a restart (the first launch has one after the permission
            // prompts) does not
            if (generation != Volatile.Read(ref _lifecycleGeneration) && FormsControl?.IsOn != true)
                return false;

            var running = State == CameraProcessorState.Enabled;

            if (running && Volatile.Read(ref _framesSinceStart) >= LiveFrame
                        && Environment.TickCount64 - Volatile.Read(ref _underexposedAt) >= PhotoFollowsExposureMs)
                return true;

            if (Environment.TickCount64 - Volatile.Read(ref _framesResetAt) >= 2000)
                return running;

            await Task.Delay(10);
        }
    }

    /// <summary>
    /// The automatic exposure fits the picture. An iPhone's front camera sends its first three pictures almost 5 stops
    /// too dark (ExposureTargetOffset -4.7) and says AdjustingExposure = false meanwhile, so the offset decides.
    /// </summary>
    private bool IsPictureExposed()
    {
#if MACCATALYST

        return true; // LiveFrame covers it

#else

        var device = CaptureDevice;

        return device == null
               || device.ExposureMode is AVCaptureExposureMode.Locked or AVCaptureExposureMode.Custom
               || Math.Abs(device.ExposureTargetOffset) < 0.5f;

#endif
    }

    /// <summary>
    /// Points the preview texture at the surface this frame came in. False when that surface is not wrapped yet.
    /// </summary>
    private bool UseSurfaceTexture(uint surface)
    {
        if (surface == 0 || surface == _previewTextureSurface)
            return true;

        lock (_lockPreviewTexture)
        {
            foreach (var known in _surfaceTextures)
            {
                if (known.Surface == surface)
                {
                    _previewTexture = known.Texture;
                    _previewTextureSurface = surface;
                    return true;
                }
            }

            if (_surfaceTextures.Count >= MaxSurfaceTextures)
                _surfaceTextures.Clear(); // wrapped again when they come back; a reader keeps the texture it took

            return false;
        }
    }

    public IMTLTexture PreviewTexture
    {
        get
        {
            lock (_lockPreviewTexture)
            {
                return _previewTexture;
            }
        }
    }

    private IMTLDevice _metalDevice;
    private readonly object _lockPreviewTexture = new();
    private int _previewTextureWidth;
    private int _previewTextureHeight;

    // GPU preview handoff — lets the paint thread wrap the latest scaled + rotated Metal
    // texture as an SKImage without any CPU readback. Populated by the preview processing
    // thread via DispatchScaleToRing; consumed by GetPreviewImageGpu on the paint thread.
    private readonly object _lockGpuPreview = new();
    private IMTLTexture _gpuPreviewTexture;
    private int _gpuPreviewWidth;
    private int _gpuPreviewHeight;
    private long _gpuPreviewFrameCounter;
    private long _gpuPreviewConsumedCounter;
    // GRContext change detection — paint thread writes via InvalidateGpuResources(), frame thread reacts.
    private volatile int _grContextChangedFlag; // 1 = context changed, frame thread must reset Metal resources

    /// <summary>
    /// Called by SkiaCamera paint thread when GRContext handle changes (background/resume).
    /// Signals the frame processing thread to reset Metal scaler + ring textures so they
    /// are recreated fresh and can be wrapped by the new context.
    /// </summary>
    public void InvalidateGpuResources()
    {
        System.Threading.Interlocked.Exchange(ref _grContextChangedFlag, 1);
    }

    // Frame processing on separate thread (ArtOfFoto pattern)
    // Camera callback just signals new frame, processing thread reads from _previewTexture
    private Thread _frameProcessingThread;
    private volatile bool _stopProcessingThread;
    private volatile bool _hasNewFrame;
    private readonly object _lockPendingBuffer = new();

    // Full-res frame callback for recording (called from camera thread)
    private Action<CVPixelBuffer, long> _fullResFrameCallback;
    private readonly object _lockFullResCallback = new();

    /// <summary>
    /// Set callback to receive full-resolution frames for recording.
    /// Callback is invoked on camera thread with CVPixelBuffer and timestamp in nanoseconds.
    /// </summary>
    public void SetFullResFrameCallback(Action<CVPixelBuffer, long> callback)
    {
        lock (_lockFullResCallback)
        {
            _fullResFrameCallback = callback;
        }
    }

    /// <summary>
    /// Clear the full-res frame callback.
    /// </summary>
    public void ClearFullResFrameCallback()
    {
        lock (_lockFullResCallback)
        {
            _fullResFrameCallback = null;
        }
    }

    // Orientation tracking properties
    private UIInterfaceOrientation _uiOrientation;
    private UIDeviceOrientation _deviceOrientation;
    private AVCaptureVideoOrientation _videoOrientation;
    private UIImageOrientation _imageOrientation;


    public Rotation CurrentRotation { get; private set; } = Rotation.rotate0Degrees;

    public AVCaptureDevice CaptureDevice
    {
        get
        {
            if (_deviceInput == null)
                return null;

            return _deviceInput.Device;
        }
    }

    public NativeCamera(SkiaCamera formsControl)
    {
        FormsControl = formsControl;
        _session = new AVCaptureSession();
        _videoDataOutput = new AVCaptureVideoDataOutput();
        _videoDataOutputQueue = new DispatchQueue("VideoDataOutput", false);
        _runtimeErrorObserver = NSNotificationCenter.DefaultCenter.AddObserver(
            AVCaptureSession.RuntimeErrorNotification, OnSessionRuntimeError, _session);
    }

    private NSObject _runtimeErrorObserver;
    private DateTime _lastRuntimeRestart;

    /// <summary>
    /// The capture session stopped on a runtime error, e.g. media services were reset when the system camera daemon
    /// restarted: the session restarts by itself, as Apple advises, instead of leaving the preview frozen.
    /// </summary>
    private void OnSessionRuntimeError(NSNotification notification)
    {
        var error = notification.UserInfo?[AVCaptureSession.ErrorKey] as NSError;
        Console.WriteLine($"[NativeCameraiOS] Session runtime error {error?.Code}: {error?.LocalizedDescription}");

        if (State != CameraProcessorState.Enabled)
            return; // the camera is not meant to run

        // once per error burst: a session that keeps failing is not restarted in a loop
        var now = DateTime.UtcNow;
        if (now - _lastRuntimeRestart < TimeSpan.FromSeconds(10))
        {
            Console.WriteLine("[NativeCameraiOS] Not restarting again so soon after the last restart");
            return;
        }
        _lastRuntimeRestart = now;

        Task.Run(() =>
        {
            try
            {
                lock (lockSetup)
                {
                    if (State != CameraProcessorState.Enabled || _session.Running)
                        return;

                    // the same session, outputs and callbacks first, as Apple's AVCam does; the preview texture is
                    // wrapped again from the first new frame, as on every start (SetupHardware)
                    ResetPreviewTexture();
                    _session.StartRunning();
                }

                if (!_session.Running)
                {
                    // the inputs died with the daemon: build the session again
                    Stop(true);
                    Start();
                }

                Console.WriteLine($"[NativeCameraiOS] Session restarted after the runtime error, running={_session.Running}");
            }
            catch (Exception e)
            {
                Console.WriteLine($"[NativeCameraiOS] Session restart after the runtime error failed: {e}");
            }
        });
    }





    #region Properties

    public CameraProcessorState State
    {
        get => _state;
        set
        {
            if (_state != value)
            {
                _state = value;
                OnPropertyChanged();

                switch (value)
                {
                    case CameraProcessorState.Enabled:
                        FormsControl.State = HardwareState.On;
                        break;
                    case CameraProcessorState.Error:
                        FormsControl.State = HardwareState.Error;
                        break;
                    default:
                        FormsControl.State = HardwareState.Off;
                        break;
                }
            }
        }
    }

    public Action<CapturedImage> PreviewCaptureSuccess { get; set; }
    public Action<CapturedImage> StillImageCaptureSuccess { get; set; }
    public Action<Exception> StillImageCaptureFailed { get; set; }
    public Action RecordingFrameAvailable;

    #endregion

    #region Setup

    private void Setup()
    {
        try
        {
            SetupHardware();
            State = CameraProcessorState.Enabled;
        }
        catch (Exception e)
        {
            LastError = $"Setup error: {e.Message}";
            State = CameraProcessorState.Error;
        }
    }

    object lockSetup = new();

    private void SetupHardware()
    {
        lock (lockSetup)
        {
            ResetPreviewTexture();

            _session.BeginConfiguration();

            try
            {
                _cameraUnitInitialized = false;

                // InputPriority lets us control ActiveFormat and ActiveVideoMin/MaxFrameDuration
                // directly. Any other preset causes iOS to override those values,
                // which prevents low-light auto-exposure from lowering FPS.
                _session.SessionPreset = AVCaptureSession.PresetInputPriority;

                AVCaptureDevice videoDevice = null;

                // Manual camera selection using same discovery session as GetAvailableCamerasPlatform
                if (FormsControl.Facing == CameraPosition.Manual && FormsControl.CameraIndex >= 0)
                {
                    var discoverySession = AVCaptureDeviceDiscoverySession.Create(
                        SkiaCamera.GetDiscoveryDeviceTypes(),
                        AVMediaTypes.Video,
                        AVCaptureDevicePosition.Unspecified);

                    var allDevices = discoverySession.Devices;
                    if (FormsControl.CameraIndex < allDevices.Length)
                    {
                        videoDevice = allDevices[FormsControl.CameraIndex];
                        Console.WriteLine($"[NativeCameraApple] Selected camera by index {FormsControl.CameraIndex}: {videoDevice.LocalizedName}");
                    }
                    else
                    {
                        Console.WriteLine($"[NativeCameraApple] Invalid camera index {FormsControl.CameraIndex} (have {allDevices.Length} devices), falling back to default");
                        videoDevice = allDevices.FirstOrDefault();
                    }
                }
                else
                {
                    // Automatic selection based on facing
                    var cameraPosition = FormsControl.Facing == CameraPosition.Selfie
                        ? AVCaptureDevicePosition.Front
                        : AVCaptureDevicePosition.Back;

                    if (UIDevice.CurrentDevice.CheckSystemVersion(13, 0) && FormsControl.Type == CameraType.Max)
                    {
                        videoDevice = AVCaptureDevice.GetDefaultDevice(AVCaptureDeviceType.BuiltInTripleCamera, AVMediaTypes.Video, cameraPosition);
                    }

                    if (videoDevice == null)
                    {
                        if (UIDevice.CurrentDevice.CheckSystemVersion(10, 2) && FormsControl.Type == CameraType.Max)
                        {
                            videoDevice = AVCaptureDevice.GetDefaultDevice(AVCaptureDeviceType.BuiltInDualCamera, AVMediaTypes.Video, cameraPosition);
                        }

                        if (videoDevice == null)
                        {
                            var videoDevices = AVCaptureDevice.DevicesWithMediaType(AVMediaTypes.Video.GetConstant());

#if MACCATALYST
                        videoDevice = videoDevices.FirstOrDefault();
#else
                            videoDevice = videoDevices.FirstOrDefault(d => d.Position == cameraPosition);
#endif
                            if (videoDevice == null)
                            {
                                State = CameraProcessorState.Error;
                                return;
                            }
                        }
                    }
                }

                var allFormats = videoDevice.Formats.ToList();
                AVCaptureDeviceFormat format = null;

                SetupStillFormats(allFormats);
                _previewSizedBuffers = false;

                // Select format based on CaptureMode
                if (FormsControl.CaptureMode == CaptureModeType.Video)
                {
                    format = SelectFormatForVideoAspect(allFormats);
                }
                else
                {
                    format = SelectOptimalFormat(allFormats, FormsControl.PhotoQuality);
                }

                NSError error;
                if (videoDevice.LockForConfiguration(out error))
                {
                    if (videoDevice.IsFocusModeSupported(AVCaptureFocusMode.ContinuousAutoFocus))
                        videoDevice.FocusMode = AVCaptureFocusMode.ContinuousAutoFocus;

                    if (videoDevice.SmoothAutoFocusSupported)
                        videoDevice.SmoothAutoFocusEnabled = true;

                    videoDevice.ActiveFormat = format;

                    // Configure frame duration to allow low-light auto-exposure adaptation.
                    // ActiveVideoMinFrameDuration = shortest frame = fastest FPS (ceiling).
                    // ActiveVideoMaxFrameDuration = longest frame  = slowest FPS (floor).
                    // By setting Max > Min the camera can slow down FPS in dim scenes
                    // to use a longer shutter speed, matching Android behaviour.
                    ApplyExposureFriendlyFrameDuration(videoDevice, format);

                    // Ensure exposure is set to continuous auto exposure during setup
                    if (videoDevice.IsExposureModeSupported(AVCaptureExposureMode.ContinuousAutoExposure))
                    {
                        videoDevice.ExposureMode = AVCaptureExposureMode.ContinuousAutoExposure;
                        System.Diagnostics.Debug.WriteLine($"[SkiaCamera SETUP] Set initial exposure mode to ContinuousAutoExposure");
                    }

                    if (videoDevice.LowLightBoostSupported)
                    {
                        videoDevice.AutomaticallyEnablesLowLightBoostWhenAvailable = true;
                        System.Diagnostics.Debug.WriteLine("[SkiaCamera SETUP] Enabled automatic low-light boost");
                    }

                    // Reset exposure bias to neutral
                    if (videoDevice.MinExposureTargetBias != videoDevice.MaxExposureTargetBias)
                    {
                        videoDevice.SetExposureTargetBias(0, null);
                        System.Diagnostics.Debug.WriteLine($"[SkiaCamera] Reset exposure bias to 0");
                    }

                    videoDevice.UnlockForConfiguration();
                }

                while (_session.Inputs.Any())
                {
                    _session.RemoveInput(_session.Inputs[0]);
                }

                // a shot asked from the photo output removed below never answers: it fails now, or the
                // capture flag stays set and every later frame is dropped (frozen, then black preview)
                _pendingPhoto?.Cancel("The camera was reconfigured while the photo was being taken");

                // Remove all existing outputs before adding new ones
                while (_session.Outputs.Any())
                {
                    _session.RemoveOutput(_session.Outputs[0]);
                }

                _deviceInput = new AVCaptureDeviceInput(videoDevice, out error);

                _exposureObserver?.Dispose();
                _exposureObserver = videoDevice.AddObserver("adjustingExposure",
                    NSKeyValueObservingOptions.New | NSKeyValueObservingOptions.Initial,
                    _ => { if (FormsControl != null) FormsControl.IsAdjustingExposure = videoDevice.AdjustingExposure; });
                if (error != null)
                {
                    Console.WriteLine($"Could not create video device input: {error.LocalizedDescription}");
                    State = CameraProcessorState.Error;
                    return;
                }

                _session.AddInput(_deviceInput);

                _photoOutput = new AVCapturePhotoOutput();

                if (_session.CanAddOutput(_photoOutput))
                {
                    _session.AddOutput(_photoOutput);
                    ConfigurePhotoOutput(videoDevice);
                }
                else
                {
                    Console.WriteLine("Could not add photo output to the session");
                    State = CameraProcessorState.Error;
                    return;
                }

                if (_session.CanAddOutput(_videoDataOutput))
                {
                    // Configure video data output BEFORE adding to session
                    _session.AddOutput(_videoDataOutput);
                    _videoDataOutput.AlwaysDiscardsLateVideoFrames = true;
                    if (OperatingSystem.IsIOSVersionAtLeast(13) || OperatingSystem.IsMacCatalystVersionAtLeast(14))
                    {
                        _videoDataOutput.AutomaticallyConfiguresOutputBufferDimensions = !_previewSizedBuffers;
                        if (_previewSizedBuffers)
                            _videoDataOutput.DeliversPreviewSizedOutputBuffers = true;
                    }
                    _videoDataOutput.WeakVideoSettings = new NSDictionary(CVPixelBuffer.PixelFormatTypeKey,
                        CVPixelFormatType.CV32BGRA);
                    _videoDataOutput.SetSampleBufferDelegate(this, _videoDataOutputQueue);

                    // Set initial video orientation from the connection
                    var videoConnection = _videoDataOutput.ConnectionFromMediaType(AVMediaTypes.Video.GetConstant());
                    if (videoConnection != null && videoConnection.SupportsVideoOrientation)
                    {
                        _videoOrientation = videoConnection.VideoOrientation;
                        System.Diagnostics.Debug.WriteLine($"[CAMERA SETUP] Initial video orientation: {_videoOrientation}");
                    }

                    ApplyVideoStabilization(videoConnection, "preview");
                }
                else
                {
                    Console.WriteLine("Could not add video data output to the session");
                    State = CameraProcessorState.Error;
                    return;
                }

                SetupCodeDetection();

                _flashSupported = videoDevice.FlashAvailable;

                var focalLengths = new List<float>();
                //var physicalFocalLength = 4.15f;
                //focalLengths.Add(physicalFocalLength);

                // Determine actual facing
                var actualFacing = FormsControl.Facing;
                if (videoDevice.Position == AVCaptureDevicePosition.Front)
                    actualFacing = CameraPosition.Selfie;
                else if (videoDevice.Position == AVCaptureDevicePosition.Back)
                    actualFacing = CameraPosition.Default;

                var cameraUnit = new CameraUnit
                {
                    Id = videoDevice.UniqueID,
                    Position = actualFacing,
                    FocalLengths = focalLengths,
                    FieldOfView = videoDevice.ActiveFormat.VideoFieldOfView,
                    Meta = FormsControl.CreateMetadata()
                };

                //other data will be filled when camera starts working..

                FormsControl.CameraDevice = cameraUnit;

                var formatDescription = videoDevice.ActiveFormat.FormatDescription as CMVideoFormatDescription;
                if (formatDescription != null)
                {
                    var dimensions = formatDescription.Dimensions;
                    PreviewWidth = (int)dimensions.Width;
                    PreviewHeight = (int)dimensions.Height;
                    FormsControl.SetRotatedContentSize(new SKSize(dimensions.Width, dimensions.Height), 0);
                }

                // Re-apply frame durations AFTER all inputs/outputs are added.
                // Adding outputs can cause the session to reset device frame durations
                // even with PresetInputPriority. This final pass ensures our
                // low-light-friendly variable FPS range survives CommitConfiguration.
                NSError fpsError;
                if (videoDevice.LockForConfiguration(out fpsError))
                {
                    ApplyExposureFriendlyFrameDuration(videoDevice, format);
                    videoDevice.UnlockForConfiguration();
                }
            }
            finally
            {
                _session.CommitConfiguration();
            }

            UpdateDetectOrientation();
        }
    }

    public int PreviewWidth { get; private set; }
    public int PreviewHeight { get; private set; }

    public List<CaptureFormat> StillFormats { get; protected set; }

    private void SetupStillFormats(List<AVCaptureDeviceFormat> allFormats)
    {
        var formats = new List<CaptureFormat>();

        try
        {
            if (allFormats != null)
            {
                var filtered = GetFilteredFormats(allFormats);

                var uniqueResolutions = filtered
                .SelectMany(PhotoSizes)
                .GroupBy(dims => new { dims.Width, dims.Height })
                .Select(group => group.First())
                .OrderByDescending(dims => dims.Width * dims.Height)
                .ToList();

                Debug.WriteLine($"[SkiaCameraApple] Found {uniqueResolutions.Count} unique still image formats:");

                for (int i = 0; i < uniqueResolutions.Count; i++)
                {
                    var dims = uniqueResolutions[i];
                    Console.WriteLine($"  [{i}] {dims.Width}x{dims.Height}");

                    formats.Add(new CaptureFormat
                    {
                        Index = i,
                        Width = (int)dims.Width,
                        Height = (int)dims.Height,
                        FormatId = $"{dims.Width}x{dims.Height}"
                    });
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SkiaCameraApple] Error getting capture formats: {ex.Message}");
        }

        StillFormats = formats;
    }

    /// <summary>
    /// Filter formats and sort by resolution
    /// </summary>
    /// <param name="allFormats"></param>
    /// <returns></returns>
    /// <summary>
    /// 8-bit 4:2:0 pixel formats: '420v' (video range) and '420f' (full range).
    /// </summary>
    private const uint FourCC420v = 0x34323076; // '420v'
    private const uint FourCC420f = 0x34323066; // '420f'

    /// <summary>
    /// True for an 8-bit 4:2:0 device format. Devices with 10-bit HDR sensors (iPhone 16 Pro,
    /// 17 Pro) list every resolution several times, once per pixel format ('420v', '420f',
    /// 'x420', 'x422'). Picking a 10-bit variant broke the first session of the process: the
    /// camera daemon produced frames at full rate while our AVCaptureVideoDataOutput (32BGRA)
    /// delivered none, a black viewfinder until any restart (measured 2026-09-11, iOS 26.6).
    /// </summary>
    private static bool IsEightBitFormat(AVCaptureDeviceFormat format)
    {
        var sub = (format.FormatDescription as CMVideoFormatDescription)?.MediaSubType ?? 0;
        return sub == FourCC420v || sub == FourCC420f;
    }

    public List<AVCaptureDeviceFormat> GetFilteredFormats(IEnumerable<AVCaptureDeviceFormat> allFormats)
    {
        var all = allFormats.ToList();
        var eightBit = all.Where(IsEightBitFormat).ToList();
        if (eightBit.Count > 0)
        {
            all = eightBit; // 10-bit variants only when nothing else exists
        }

        var availableFormats = all
            .Where(f => PhotoSizes(f).Length > 0)
            .Select(f => new
            {
                Format = f,
                VideoDims = (f.FormatDescription as CMVideoFormatDescription)?.Dimensions ?? new CMVideoDimensions()
            })
            .Where(f => IsPreviewSizeSuitable(f.VideoDims))
            .OrderByDescending(f => PhotoPixels(LargestPhotoSize(f.Format)))
            .Select(f => f.Format)
            .ToList();

        return availableFormats;
    }

    /// <summary>
    /// Determines if video dimensions are suitable for preview
    /// </summary>
    /// <param name="dimensions"></param>
    /// <returns></returns>
    private bool IsPreviewSizeSuitable(CMVideoDimensions dimensions)
    {
        var width = dimensions.Width;
        var height = dimensions.Height;

        // Minimum resolution threshold
        if (width < 640 || height < 480)
            return false;

        // limit preview size for performance
        var videoPixels = width * height;

        // Allow up to 1080p - GPU scaling handles high-res efficiently
        var maxVideoPixels = 1920 * 1080;

        if (videoPixels > maxVideoPixels)
            return false;

        // Reject unusual aspect ratios that might indicate non-standard formats
        var aspectRatio = (double)width / height;
        if (aspectRatio < 0.5 || aspectRatio > 2.5)
            return false;

        return true;
    }

    /// <summary>
    /// Format details structure for AOT compatibility
    /// </summary>
    private struct FormatDetail
    {
        public AVCaptureDeviceFormat Format { get; init; }
        public CMVideoDimensions StillDims { get; init; }
        public CMVideoDimensions VideoDims { get; init; }
        public int StillPixels { get; init; }
    }

    /// <summary>
    /// Photo sizes a format can deliver through AVCapturePhotoOutput. iOS 16+ lists them all
    /// (supportedMaxPhotoDimensions: 48 MP sensors offer 12/24/48 MP on the same format); older
    /// systems only know the format's single high-resolution still size.
    /// </summary>
    private static CMVideoDimensions[] PhotoSizes(AVCaptureDeviceFormat format)
    {
        if (OperatingSystem.IsIOSVersionAtLeast(16) || OperatingSystem.IsMacCatalystVersionAtLeast(16))
        {
            var sizes = format.SupportedMaxPhotoDimensions;
            if (sizes != null && sizes.Length > 0)
            {
                return sizes.Where(d => d.Width > 0 && d.Height > 0).ToArray();
            }
        }

        var dims = format.HighResolutionStillImageDimensions;
        return dims.Width > 0 && dims.Height > 0 ? new[] { dims } : Array.Empty<CMVideoDimensions>();
    }

    private static CMVideoDimensions LargestPhotoSize(AVCaptureDeviceFormat format)
        => PhotoSizes(format).OrderByDescending(PhotoPixels).FirstOrDefault();

    private static int PhotoPixels(CMVideoDimensions dims) => dims.Width * dims.Height;

    /// <summary>One entry per (format, photo size), largest photo first.</summary>
    private static List<FormatDetail> GetFormatDetails(IEnumerable<AVCaptureDeviceFormat> formats)
    {
        return formats
            .SelectMany(f => PhotoSizes(f).Select(size => new FormatDetail
            {
                Format = f,
                StillDims = size,
                VideoDims = (f.FormatDescription as CMVideoFormatDescription)?.Dimensions ?? new CMVideoDimensions(),
                StillPixels = PhotoPixels(size)
            }))
            .OrderByDescending(d => d.StillPixels)
            .ToList();
    }

    /// <summary>
    /// Select optimal format based on quality requirements
    /// </summary>
    /// <param name="allFormats"></param>
    /// <param name="quality"></param>
    /// <returns></returns>
    /// <summary>
    /// 48 MP sensors deliver their full-size photo only on the full-sensor format (4032x3024
    /// video at 30 fps on iPhone 16 Pro), which the preview filter rejects. For Max that format
    /// is taken anyway, the smallest such video, and the video output asked for preview-sized
    /// buffers so the frame pipeline stays at ~1080p. Default when nothing beats
    /// <paramref name="stillPixels"/>.
    /// </summary>
    private static FormatDetail SelectLargerPhotoFormat(List<AVCaptureDeviceFormat> allFormats, int stillPixels)
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(13))
            return default;

        var eightBit = allFormats.Where(IsEightBitFormat).ToList();
        return GetFormatDetails(eightBit.Count > 0 ? eightBit : allFormats)
            .Where(d => d.StillPixels > stillPixels && d.VideoDims.Width >= 640 && d.VideoDims.Height >= 480)
            .OrderByDescending(d => d.StillPixels)
            .ThenBy(d => d.VideoDims.Width * d.VideoDims.Height)
            .FirstOrDefault();
    }

    /// <summary>The active format's video is larger than the frame pipeline takes: ask AVFoundation for preview-sized buffers.</summary>
    private bool _previewSizedBuffers;

    private AVCaptureDeviceFormat SelectOptimalFormat(List<AVCaptureDeviceFormat> allFormats, CaptureQuality quality)
    {
        var availableFormats = GetFilteredFormats(allFormats);

        if (!availableFormats.Any())
        {
            Console.WriteLine("[NativeCameraiOS] No valid formats found, using first available");
            _photoDims = allFormats.Count > 0 ? LargestPhotoSize(allFormats[0]) : default;
            return allFormats.FirstOrDefault();
        }

        var formatDetails = GetFormatDetails(availableFormats);

        //Console.WriteLine($"[NativeCameraiOS] Available formats for quality {quality}:");
        //foreach (var detail in formatDetails)
        //{
        //    Console.WriteLine($"  Still: {detail.StillDims.Width}x{detail.StillDims.Height} ({detail.StillPixels:N0} pixels), Video: {detail.VideoDims.Width}x{detail.VideoDims.Height}");
        //}

        var selectedDetail = quality switch
        {
            CaptureQuality.Max => GetManualFormatDetail(formatDetails, 0),
            CaptureQuality.High => SelectFormatByPixelBudget(formatDetails, 12.5),
            CaptureQuality.Medium => SelectFormatByPixelBudget(formatDetails, 10.5),
            CaptureQuality.Low => SelectFormatByPixelBudget(formatDetails, 4.0),
            CaptureQuality.Preview => SelectPreviewFormat(formatDetails),
            CaptureQuality.Manual => GetManualFormatDetail(formatDetails, FormsControl.PhotoFormatIndex),
            _ => formatDetails.First()
        };

        Console.WriteLine($"[NativeCameraiOS] Selected format: Still {selectedDetail.StillDims.Width}x{selectedDetail.StillDims.Height}, Video {selectedDetail.VideoDims.Width}x{selectedDetail.VideoDims.Height} for quality {quality}");

        _photoDims = selectedDetail.StillDims;

        if (quality == CaptureQuality.Max)
        {
            var bigger = SelectLargerPhotoFormat(allFormats, selectedDetail.StillPixels);
            if (bigger.Format != null)
            {
                Console.WriteLine($"[NativeCameraiOS] Max: still {bigger.StillDims.Width}x{bigger.StillDims.Height} needs video {bigger.VideoDims.Width}x{bigger.VideoDims.Height}, preview-sized buffers");
                _photoDims = bigger.StillDims;
                _previewSizedBuffers = true;
                return bigger.Format;
            }
        }

        return selectedDetail.Format;
    }

    /// <summary>
    /// Select format by quality percentile
    /// </summary>
    /// <param name="formatDetails"></param>
    /// <param name="percentile"></param>
    /// <returns></returns>
    /// <summary>
    /// Largest distinct still size whose pixel count does not exceed <paramref name="megapixels"/>,
    /// the video format for it chosen like a manual pick (closest to 720p). A budget means the
    /// same photo size on every device that can provide it; a percentile of the format list did
    /// not, since the list length depends on how many resolutions a sensor exposes (and 10-bit
    /// duplicates). Falls back to the smallest still size when nothing fits the budget.
    /// </summary>
    private FormatDetail SelectFormatByPixelBudget(List<FormatDetail> formatDetails, double megapixels)
    {
        if (StillFormats == null || StillFormats.Count == 0)
        {
            return formatDetails.First();
        }

        var budget = megapixels * 1_000_000;
        var stillIndex = StillFormats.Count - 1; // StillFormats is sorted largest first
        for (int i = 0; i < StillFormats.Count; i++)
        {
            if ((double)StillFormats[i].Width * StillFormats[i].Height <= budget)
            {
                stillIndex = i;
                break;
            }
        }

        return GetManualFormatDetail(formatDetails, stillIndex);
    }

    private FormatDetail SelectFormatByQuality(List<FormatDetail> formatDetails, double percentile)
    {
        // The percentile walks the DISTINCT still sizes (StillFormats, largest first), then the
        // video format for that still size is chosen like a manual pick (closest to 720p).
        // Indexing the flat list was arbitrary: devices list one resolution several times (one
        // entry per pixel format), so "the middle entry" landed on whatever duplicate sat there.
        if (StillFormats != null && StillFormats.Count > 0)
        {
            var stillIndex = Math.Clamp((int)(StillFormats.Count * percentile), 0, StillFormats.Count - 1);
            return GetManualFormatDetail(formatDetails, stillIndex);
        }

        var index = (int)(formatDetails.Count * percentile);
        var result = formatDetails.Skip(index).FirstOrDefault();
        return result.Format != null ? result : formatDetails.First();
    }

    /// <summary>
    /// Select optimal format for preview quality
    /// </summary>
    /// <param name="formatDetails"></param>
    /// <returns></returns>
    private FormatDetail SelectPreviewFormat(List<FormatDetail> formatDetails)
    {
        // For preview, prioritize reasonable video dimensions for smooth performance
        var videoPixelLimit = 1920 * 1080; // Max 1080p video for good performance

        var result = formatDetails
            .Where(d => d.VideoDims.Width * d.VideoDims.Height <= videoPixelLimit)
            .Where(d => d.StillDims.Width >= 1920 && d.StillDims.Height >= 1080) // Still want decent still quality
            .OrderByDescending(d => d.VideoDims.Width * d.VideoDims.Height) // Pick the best video quality within limit
            .FirstOrDefault();

        // Fallback: if no format meets both criteria, pick smallest video dimensions
        if (result.Format == null)
        {
            result = formatDetails
                .OrderBy(d => d.VideoDims.Width * d.VideoDims.Height)
                .First();
        }

        return result;
    }

    /// <summary>
    /// Select format whose video dimensions aspect ratio best matches the intended video format
    /// based on VideoQuality/VideoFormatIndex.
    /// </summary>
    private AVCaptureDeviceFormat SelectFormatForVideoAspect(List<AVCaptureDeviceFormat> allFormats)
    {
        var availableFormats = GetFilteredFormats(allFormats);
        if (!availableFormats.Any())
        {
            Console.WriteLine("[NativeCameraiOS] No valid formats found for video aspect selection, using first available");
            _photoDims = allFormats.Count > 0 ? LargestPhotoSize(allFormats[0]) : default;
            return allFormats.FirstOrDefault();
        }

        var formatDetails = availableFormats.Select(f => new FormatDetail
        {
            Format = f,
            StillDims = LargestPhotoSize(f),
            VideoDims = (f.FormatDescription as CMVideoFormatDescription)?.Dimensions ?? new CMVideoDimensions(),
            StillPixels = PhotoPixels(LargestPhotoSize(f))
        }).ToList();

        // Determine target video dimensions from current VideoQuality settings
        int targetW = 1920, targetH = 1080;
        try
        {
            var (_, settings) = GetVideoPresetAndSettings(FormsControl.VideoQuality);
            if (settings != null)
            {
                targetW = ((NSNumber)settings[AVVideo.WidthKey])?.Int32Value ?? targetW;
                targetH = ((NSNumber)settings[AVVideo.HeightKey])?.Int32Value ?? targetH;
            }
            else if (FormsControl.VideoQuality == VideoQuality.Manual)
            {
                var predefined = GetPredefinedVideoFormats();
                if (FormsControl.VideoFormatIndex >= 0 && FormsControl.VideoFormatIndex < predefined.Count)
                {
                    var sel = predefined[FormsControl.VideoFormatIndex];
                    targetW = sel.Width;
                    targetH = sel.Height;
                }
            }
        }
        catch { }

        double targetAR = targetH > 0 ? (double)targetW / targetH : 16.0 / 9.0;

        // Determine target FPS
        double targetFps = 30.0;
        if (FormsControl.VideoQuality == VideoQuality.Ultra)
        {
            targetFps = 60.0;
        }

        var best = formatDetails
            .Select(d => new
            {
                d,
                ar = d.VideoDims.Height > 0 ? (double)d.VideoDims.Width / d.VideoDims.Height : 0.0,
                maxFps = GetMaxFps(d.Format),
                supportsTargetFps = SupportsFps(d.Format, targetFps)
            })
            .OrderBy(x => Math.Abs(x.ar - targetAR)) // 1. Aspect Ratio
            .ThenByDescending(x => x.supportsTargetFps) // 2. Must support target FPS
            .ThenBy(x => Math.Abs((x.d.VideoDims.Width * x.d.VideoDims.Height) - (targetW * targetH))) // 3. Closest Resolution to Target
            .ThenBy(x => Math.Abs(x.maxFps - targetFps)) // 4. Closest Max FPS (prefer 60 over 240 for 60 target)
            .FirstOrDefault();

        var chosen = best?.d.Format ?? availableFormats.First();
        _photoDims = LargestPhotoSize(chosen);
        Debug.WriteLine($"[NativeCameraiOS] Selected format for video aspect {targetW}x{targetH}: Video {best?.d.VideoDims.Width}x{best?.d.VideoDims.Height} @ {best?.maxFps}fps (Supports {targetFps}: {best?.supportsTargetFps})");
        return chosen;
    }

    private bool SupportsFps(AVCaptureDeviceFormat format, double targetFps)
    {
        foreach (var range in format.VideoSupportedFrameRateRanges)
        {
            // Check if targetFps is within range (with small epsilon for float comparison)
            if (range.MinFrameRate <= targetFps + 0.1 && range.MaxFrameRate >= targetFps - 0.1)
                return true;
        }
        return false;
    }

    private double GetMaxFps(AVCaptureDeviceFormat format)
    {
        double max = 0;
        foreach (var range in format.VideoSupportedFrameRateRanges)
        {
            if (range.MaxFrameRate > max) max = range.MaxFrameRate;
        }
        return max;
    }

    /// <summary>
    /// Configures ActiveVideoMinFrameDuration / ActiveVideoMaxFrameDuration on the device
    /// so that auto-exposure can lower FPS in low-light conditions instead of underexposing.
    /// Must be called while the device is locked for configuration.
    /// </summary>
    private void ApplyExposureFriendlyFrameDuration(AVCaptureDevice device, AVCaptureDeviceFormat format)
    {
        // Determine target (ceiling) FPS based on mode and quality settings
        double targetFps;

        if (FormsControl.CaptureMode == CaptureModeType.Video)
        {
            if (FormsControl.VideoQuality == VideoQuality.Ultra)
            {
                targetFps = 60.0;
            }
            else if (FormsControl.VideoQuality == VideoQuality.Manual)
            {
                // Manual: derive FPS from the selected predefined format
                var predefined = GetPredefinedVideoFormats();
                var idx = FormsControl.VideoFormatIndex;
                if (idx >= 0 && idx < predefined.Count)
                {
                    targetFps = predefined[idx].FrameRate;
                }
                else
                {
                    targetFps = 30.0;
                }
            }
            else
            {
                targetFps = 30.0;
            }
        }
        else
        {
            // Photo/Still mode: cap at 30fps, allow generous slow-down for exposure
            targetFps = 30.0;
        }

        // Find a supported range whose MaxFrameRate covers our target
        AVFrameRateRange bestRange = null;
        foreach (var range in format.VideoSupportedFrameRateRanges)
        {
            if (range.MaxFrameRate >= targetFps - 0.1)
            {
                if (bestRange == null || Math.Abs(range.MaxFrameRate - targetFps) < Math.Abs(bestRange.MaxFrameRate - targetFps))
                {
                    bestRange = range;
                }
            }
        }

        if (bestRange == null)
        {
            Console.WriteLine($"[NativeCameraiOS] No frame-rate range covers {targetFps}fps; leaving defaults. Ranges: {string.Join(", ", format.VideoSupportedFrameRateRanges.Select(r => $"[{r.MinFrameRate}-{r.MaxFrameRate}]"))}");
            return;
        }

        // Compute the low-light floor FPS — never below to keep preview smooth.
        int floorFps = SkiaCamera.MinFps;

        // Clamp floor to the range supported by the format
        double actualFloor = Math.Max(floorFps, bestRange.MinFrameRate);

        try
        {
            // MinFrameDuration = shortest frame = fastest FPS (ceiling)
            device.ActiveVideoMinFrameDuration = new CMTime(1, (int)targetFps);
            // MaxFrameDuration = longest frame  = slowest FPS (floor, allows longer exposure)
            device.ActiveVideoMaxFrameDuration = new CMTime(1, (int)actualFloor);
            Debug.WriteLine($"[NativeCameraiOS] Set FPS range: {actualFloor}-{targetFps}fps (mode={FormsControl.CaptureMode}, quality={FormsControl.VideoQuality})");
        }
        catch (Exception e)
        {
            Console.WriteLine($"[NativeCameraiOS] Failed to set FPS range: {e.Message}");
        }
    }

    /// <summary>
    /// Get manual format by index from StillFormats array
    /// </summary>
    /// <param name="formatDetails"></param>
    /// <param name="formatIndex"></param>
    /// <returns></returns>
    private FormatDetail GetManualFormatDetail(List<FormatDetail> formatDetails, int formatIndex)
    {
        if (formatIndex < 0 || formatIndex >= StillFormats.Count)
        {
            Console.WriteLine($"[NativeCameraiOS] Invalid PhotoFormatIndex {formatIndex}, using Max quality");
            return formatDetails.First();
        }

        // Get the desired still resolution from StillFormats
        var desiredFormat = StillFormats[formatIndex];
        Debug.WriteLine($"[NativeCameraiOS] Manual selection: looking for still format {desiredFormat.Width}x{desiredFormat.Height}");

        // Find all formats that match the desired still resolution
        // Note: formatDetails already contains only formats with acceptable video dimensions from GetFilteredFormats
        var matchingFormats = formatDetails
            .Where(d => d.StillDims.Width == desiredFormat.Width && d.StillDims.Height == desiredFormat.Height)
            .ToList();

        if (!matchingFormats.Any())
        {
            Console.WriteLine($"[NativeCameraiOS] No formats found with still resolution {desiredFormat.Width}x{desiredFormat.Height} and acceptable video dimensions");
            Console.WriteLine($"[NativeCameraiOS] Available formats all have acceptable video dimensions, selecting best still quality");
            return formatDetails.First(); // Best still quality with acceptable video
        }

        // All matching formats already have acceptable video dimensions, so pick the best one
        // Prefer video resolution closest to 720p for optimal performance
        var preferredVideoPixels = 1280 * 720;
        var selectedFormat = matchingFormats
            .OrderBy(f => Math.Abs((f.VideoDims.Width * f.VideoDims.Height) - preferredVideoPixels))
            .First();

        Console.WriteLine($"[NativeCameraiOS] Manual selection: selected still {selectedFormat.StillDims.Width}x{selectedFormat.StillDims.Height}, video {selectedFormat.VideoDims.Width}x{selectedFormat.VideoDims.Height}");

        return selectedFormat;
    }

    #endregion

    #region INativeCamera Implementation

    /// <summary>Moves on with every Stop: a start that was asked before it does not run after it.</summary>
    private int _lifecycleGeneration;

    public void Start()
    {
        if (State == CameraProcessorState.Enabled && _session.Running)
            return;

        var generation = Volatile.Read(ref _lifecycleGeneration);
        if (MainThread.IsMainThread)
        {
            // session setup and StartRunning wait for the system camera daemon (Apple: never on the main thread);
            // the UI froze for it on every start, and for 9 s when the daemon crashed meanwhile
            Task.Run(() => StartCore(generation));
            return;
        }

        StartCore(generation);
    }

    private void StartCore(int generation)
    {
        lock (lockSetup)
        {
            if (generation != Volatile.Read(ref _lifecycleGeneration))
                return; // stopped meanwhile

            if (State == CameraProcessorState.Enabled && _session.Running)
                return;

            try
            {
                Setup();

                _session.StartRunning();

                if (generation != Volatile.Read(ref _lifecycleGeneration))
                {
                    // stopped while the session was starting
                    _session.StopRunning();
                    State = CameraProcessorState.None;
                    return;
                }

                State = CameraProcessorState.Enabled;

                // Apply current flash modes after session starts
                ApplyFlashMode();

                MainThread.BeginInvokeOnMainThread(() =>
                {
                    DeviceDisplay.Current.KeepScreenOn = true;
                });
            }
            catch (Exception e)
            {
                Console.WriteLine($"[NativeCameraiOS] Start error: {e}");
                State = CameraProcessorState.Error;
            }
        }
    }

    public void Stop(bool force = false)
    {
        Interlocked.Increment(ref _lifecycleGeneration);

        // Stop frame processing thread first
        StopFrameProcessingThread();

        SetCapture(null);

        // Clear raw frame data
        lock (_lockRawFrame)
        {
            _latestRawFrame?.Dispose();
            _latestRawFrame = null;
        }


        if (State == CameraProcessorState.None && !force)
            return;

        if (State != CameraProcessorState.Enabled && !force)
        {
            State = CameraProcessorState.None;
            return; //avoid spam
        }

        try
        {
            _exposureObserver?.Dispose();
            _exposureObserver = null;
            if (FormsControl != null)
                FormsControl.IsAdjustingExposure = false;

            _session.StopRunning();

            State = CameraProcessorState.None;

            // consumers clear their overlays on camera flip / restart
            if (_codesReported)
            {
                _codesReported = false;
                FormsControl?.RaiseCodesDetected(Array.Empty<DetectedCode>());
            }

            MainThread.BeginInvokeOnMainThread(() =>
            {
                DeviceDisplay.Current.KeepScreenOn = false;
            });
        }
        catch (Exception e)
        {
            Console.WriteLine($"[NativeCameraiOS] Stop error: {e}");
            State = CameraProcessorState.Error;
        }
    }

    public void SetFlashMode(FlashMode mode)
    {
        _flashMode = mode;
        ApplyFlashMode();
    }

    public FlashMode GetFlashMode()
    {
        return _flashMode;
    }

    private void ApplyFlashMode()
    {
        if (!_flashSupported || _deviceInput?.Device == null)
            return;

        NSError error;
        if (_deviceInput.Device.LockForConfiguration(out error))
        {
            try
            {
                if (_deviceInput.Device.HasTorch)
                {
                    switch (_flashMode)
                    {
                        case FlashMode.Off:
                            _deviceInput.Device.TorchMode = AVCaptureTorchMode.Off;
                            break;
                        case FlashMode.On:
                            _deviceInput.Device.TorchMode = AVCaptureTorchMode.On;
                            break;
                        case FlashMode.Strobe:
                            // Future implementation for strobe mode
                            // For now, treat as On
                            _deviceInput.Device.TorchMode = AVCaptureTorchMode.On;
                            break;
                    }
                }
            }
            finally
            {
                _deviceInput.Device.UnlockForConfiguration();
            }
        }
    }

    public void SetCaptureFlashMode(CaptureFlashMode mode)
    {
        _captureFlashMode = mode;
    }

    public CaptureFlashMode GetCaptureFlashMode()
    {
        return _captureFlashMode;
    }

    public bool IsFlashSupported()
    {
        return _flashSupported;
    }

    public bool IsAutoFlashSupported()
    {
        return _flashSupported; // iOS supports auto flash when flash is available
    }

    /// <summary>
    /// Session-level photo output setup, after the output joined the session and the active
    /// format is set: the largest photo it may deliver (the size chosen with the format) and the
    /// highest processing quality a shot may ask for.
    /// </summary>
    private void ConfigurePhotoOutput(AVCaptureDevice device)
    {
        if (_photoOutput == null)
            return;

        try
        {
            if (OperatingSystem.IsIOSVersionAtLeast(16) || OperatingSystem.IsMacCatalystVersionAtLeast(16))
            {
                // must be one of the active format's sizes, or AVFoundation throws
                var sizes = PhotoSizes(device.ActiveFormat);
                var target = sizes.Any(d => d.Width == _photoDims.Width && d.Height == _photoDims.Height)
                    ? _photoDims
                    : LargestPhotoSize(device.ActiveFormat);
                if (target.Width > 0)
                {
                    _photoOutput.MaxPhotoDimensions = target;
                    _photoDims = target;
                }
            }
            else
            {
                _photoOutput.IsHighResolutionCaptureEnabled = true;
                _photoDims = device.ActiveFormat.HighResolutionStillImageDimensions;
            }

            _photoOutput.MaxPhotoQualityPrioritization = AVCapturePhotoQualityPrioritization.Quality;

            Console.WriteLine($"[NativeCameraiOS] Photo output: max {_photoDims.Width}x{_photoDims.Height}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[NativeCameraiOS] Photo output setup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Settings for one shot: JPEG, the chosen photo size, the flash mode, and the processing
    /// quality (multi-frame fusion and stabilization when VideoStabilization is on or the photo
    /// is larger than 12 MP, the fastest shot otherwise), which replaces the old still image
    /// stabilization switch.
    /// </summary>
    private AVCapturePhotoSettings CreatePhotoSettings()
    {
        var codec = new NSDictionary<NSString, NSObject>(AVVideo.CodecKey, AVVideoCodecType.Jpeg.GetConstant());
        var settings = AVCapturePhotoSettings.FromFormat(codec);

        if (OperatingSystem.IsIOSVersionAtLeast(16) || OperatingSystem.IsMacCatalystVersionAtLeast(16))
        {
            if (_photoDims.Width > 0)
                settings.MaxPhotoDimensions = _photoDims;
        }
        else
        {
            settings.IsHighResolutionPhotoEnabled = true;
        }

        if (_flashSupported && _deviceInput?.Device?.HasFlash == true)
        {
            var mode = _captureFlashMode switch
            {
                CaptureFlashMode.On => AVCaptureFlashMode.On,
                CaptureFlashMode.Auto => AVCaptureFlashMode.Auto,
                _ => AVCaptureFlashMode.Off
            };
            var supported = _photoOutput.SupportedFlashModes;
            if (supported != null && supported.Contains(mode))
                settings.FlashMode = mode;
        }

        // Speed never delivers more than 12 MP (measured on iPhone 16 Pro: asked 8064x6048, got
        // 4032x3024), so the larger sizes take Balanced whatever the stabilization switch says
        var large = PhotoPixels(_photoDims) > 12_500_000;
        settings.PhotoQualityPrioritization = FormsControl.VideoStabilization || large
            ? AVCapturePhotoQualityPrioritization.Balanced
            : AVCapturePhotoQualityPrioritization.Speed;

        return settings;
    }

    /// <summary>Hands one AVCapturePhotoOutput shot (or its error) back as a task.</summary>
    private sealed class PhotoCaptureDelegate : AVCapturePhotoCaptureDelegate
    {
        private readonly TaskCompletionSource<NSData> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<NSData> Task => _result.Task;

        public override void DidFinishProcessingPhoto(AVCapturePhotoOutput output, AVCapturePhoto photo, NSError error)
        {
            if (error != null)
            {
                _result.TrySetException(new NSErrorException(error));
                return;
            }

            // the shot keeps its full-size picture until it is released: never leave that to the collector
            using var shot = photo;
            var data = shot?.FileDataRepresentation;
            if (data == null)
                _result.TrySetException(new InvalidOperationException("The photo output returned no data"));
            else
                _result.TrySetResult(data);
        }

        /// <summary>The output this shot was asked from is gone: no answer will come.</summary>
        public void Cancel(string reason) => _result.TrySetException(new InvalidOperationException(reason));

        public override void DidFinishCapture(AVCapturePhotoOutput captureOutput, AVCaptureResolvedPhotoSettings resolvedSettings, NSError error)
        {
            if (error != null)
                _result.TrySetException(new NSErrorException(error));
            else
                _result.TrySetException(new InvalidOperationException("The capture finished without a photo"));
        }
    }

    private void ApplyVideoStabilization(AVCaptureConnection connection, string target)
    {
        if (connection == null)
        {
            Debug.WriteLine($"[NativeCamera.Apple] No {target} connection available for stabilization");
            return;
        }

        if (!connection.SupportsVideoStabilization)
        {
            Debug.WriteLine($"[NativeCamera.Apple] {target} connection does not support video stabilization");
            return;
        }

        connection.PreferredVideoStabilizationMode = FormsControl.VideoStabilization
              ? AVCaptureVideoStabilizationMode.Standard
            : AVCaptureVideoStabilizationMode.Off;
    }

    public void SetZoom(float zoom)
    {
        if (_deviceInput?.Device == null)
            return;

        _zoomScale = zoom;

        NSError error;
        if (_deviceInput.Device.LockForConfiguration(out error))
        {
            try
            {
                var clampedZoom = (nfloat)Math.Max(_deviceInput.Device.MinAvailableVideoZoomFactor,
                    Math.Min(zoom, _deviceInput.Device.MaxAvailableVideoZoomFactor));

                _deviceInput.Device.VideoZoomFactor = clampedZoom;
            }
            finally
            {
                _deviceInput.Device.UnlockForConfiguration();
            }
        }
    }

    /// <summary>
    /// Sets manual exposure settings for the camera
    /// </summary>
    /// <param name="iso">ISO sensitivity value</param>
    /// <param name="shutterSpeed">Shutter speed in seconds</param>
    public bool SetManualExposure(float iso, float shutterSpeed)
    {
        if (_deviceInput?.Device == null)
            return false;

        NSError error;
        if (_deviceInput.Device.LockForConfiguration(out error))
        {
            try
            {
                if (_deviceInput.Device.IsExposureModeSupported(AVCaptureExposureMode.Custom))
                {
                    var duration = CMTime.FromSeconds(shutterSpeed, 1000000000);
                    _deviceInput.Device.LockExposure(duration, iso, null);

                    System.Diagnostics.Debug.WriteLine($"[iOS MANUAL] Set ISO: {iso}, Shutter: {shutterSpeed}s");
                    return true;
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("[iOS MANUAL] Custom exposure mode not supported");
                }
            }
            finally
            {
                _deviceInput.Device.UnlockForConfiguration();
            }
        }

        return false;
    }

    /// <summary>
    /// Sets the camera to automatic exposure mode
    /// </summary>
    public void SetAutoExposure()
    {
        if (_deviceInput?.Device == null)
            return;

        NSError error;
        if (_deviceInput.Device.LockForConfiguration(out error))
        {
            try
            {
                if (_deviceInput.Device.IsExposureModeSupported(AVCaptureExposureMode.ContinuousAutoExposure))
                {
                    _deviceInput.Device.ExposureMode = AVCaptureExposureMode.ContinuousAutoExposure;
                    System.Diagnostics.Debug.WriteLine("[iOS AUTO] Set to ContinuousAutoExposure mode");
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("[iOS AUTO] ContinuousAutoExposure mode not supported");
                }

                if (_deviceInput.Device.LowLightBoostSupported)
                {
                    _deviceInput.Device.AutomaticallyEnablesLowLightBoostWhenAvailable = true;
                    System.Diagnostics.Debug.WriteLine("[iOS AUTO] Enabled automatic low-light boost");
                }
            }
            finally
            {
                _deviceInput.Device.UnlockForConfiguration();
            }
        }
    }

    /// <summary>
    /// Gets the currently selected capture format
    /// </summary>
    /// <returns>Current capture format or null if not available</returns>
    public CaptureFormat GetCurrentCaptureFormat()
    {
        try
        {
            if (_deviceInput?.Device?.ActiveFormat != null)
            {
                var activeFormat = _deviceInput.Device.ActiveFormat;
                var stillDimensions = _photoDims.Width > 0 ? _photoDims : LargestPhotoSize(activeFormat);

                return new CaptureFormat
                {
                    Index = -1,
                    Width = (int)stillDimensions.Width,
                    Height = (int)stillDimensions.Height,
                    FormatId = $"ios_{_deviceInput.Device.UniqueID}_{stillDimensions.Width}x{stillDimensions.Height}"
                };
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[NativeCameraiOS] GetCurrentCaptureFormat error: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Gets the manual exposure capabilities and recommended settings for the camera
    /// </summary>
    /// <returns>Camera manual exposure range information</returns>
    public CameraManualExposureRange GetExposureRange()
    {
        if (_deviceInput?.Device == null)
        {
            return new CameraManualExposureRange(0, 0, 0, 0, false, null);
        }

        try
        {
            bool isSupported = _deviceInput.Device.IsExposureModeSupported(AVCaptureExposureMode.Custom);

            if (!isSupported)
            {
                return new CameraManualExposureRange(0, 0, 0, 0, false, null);
            }

            float minISO = _deviceInput.Device.ActiveFormat.MinISO;
            float maxISO = _deviceInput.Device.ActiveFormat.MaxISO;
            float minShutter = (float)_deviceInput.Device.ActiveFormat.MinExposureDuration.Seconds;
            float maxShutter = (float)_deviceInput.Device.ActiveFormat.MaxExposureDuration.Seconds;

            var baselines = new CameraExposureBaseline[]
            {
                new CameraExposureBaseline(100, 1.0f/60.0f, "Indoor", "Office/bright indoor lighting"),
                new CameraExposureBaseline(400, 1.0f/30.0f, "Mixed", "Dim indoor/overcast outdoor"),
                new CameraExposureBaseline(800, 1.0f/15.0f, "Low Light", "Evening/dark indoor")
            };

            System.Diagnostics.Debug.WriteLine($"[iOS RANGE] ISO: {minISO}-{maxISO}, Shutter: {minShutter}-{maxShutter}s");

            return new CameraManualExposureRange(minISO, maxISO, minShutter, maxShutter, true, baselines);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[iOS RANGE] Error: {ex.Message}");
            return new CameraManualExposureRange(0, 0, 0, 0, false, null);
        }
    }

    public void ApplyDeviceOrientation(int orientation)
    {
        UpdateOrientationFromMainThread();
    }

    /// <summary>
    /// Handles bitmap orientation for still captures with proper dimension swapping for rotations.
    /// Combines sensor orientation with device rotation to produce correctly oriented output.
    /// </summary>
    /// <param name="bitmap">Source bitmap from camera sensor (in sensor's natural orientation)</param>
    /// <param name="sensor">Sensor rotation relative to device (CurrentRotation)</param>
    /// <param name="deviceRotation">Physical device rotation in degrees (0, 90, 180, 270)</param>
    /// <param name="flip">Whether to flip horizontally (for selfie camera)</param>
    /// <returns>Rotated bitmap with correct dimensions for user processing</returns>
    public SKBitmap HandleOrientationForStillCapture(SKBitmap bitmap, double sensor, int deviceRotation, bool flip)
    {
        // Calculate final rotation: device rotation minus sensor offset
        // Sensor tells us how raw image is rotated from device portrait
        // deviceRotation tells us current device orientation
        // We subtract to align image with current device orientation
        var finalRotation = (deviceRotation - (int)sensor + 360) % 360;

        // Portrait orientations need an additional 180° flip for correct orientation
        if (deviceRotation == 0 || deviceRotation == 180)
        {
            finalRotation = (finalRotation + 180) % 360;
        }

        Debug.WriteLine($"[STILL CAPTURE] sensor: {sensor}°, deviceRotation: {deviceRotation}°, finalRotation: {finalRotation}°, isSelfie: {flip}");

        SKBitmap rotated;
        switch (finalRotation)
        {
            case 180: //iphone landscape on left side
                if (flip)
                {
                    rotated = new SKBitmap(bitmap.Width, bitmap.Height);
                    using (var surface = new SKCanvas(rotated))
                    {
                        surface.Translate(0, bitmap.Height);
                        surface.Scale(1, -1);
                        surface.DrawBitmap(bitmap, 0, 0);
                    }
                    return rotated;
                }
                return bitmap;

            case 270: //iphone portrait upside down
                rotated = new SKBitmap(bitmap.Height, bitmap.Width);
                using (var surface = new SKCanvas(rotated))
                {
                    surface.Translate(0, rotated.Height);
                    surface.RotateDegrees(270);
                    if (flip)
                    {
                        surface.Scale(1, -1);
                        surface.Translate(0, -bitmap.Height);
                    }
                    surface.DrawBitmap(bitmap, 0, 0);
                }
                return rotated;

            case 90: //iphone portrait
                rotated = new SKBitmap(bitmap.Height, bitmap.Width);
                using (var surface = new SKCanvas(rotated))
                {
                    surface.Translate(rotated.Width, 0);
                    surface.RotateDegrees(90);
                    if (flip)
                    {
                        surface.Scale(1, -1);
                        surface.Translate(0, -bitmap.Height);
                    }
                    surface.DrawBitmap(bitmap, 0, 0);
                }
                return rotated;

            case 0: //iphone landscape on right side
            case 360: //cant happen?
                rotated = new SKBitmap(bitmap.Width, bitmap.Height);
                if (!flip)
                {
                    using (var surface = new SKCanvas(rotated))
                    {
                        surface.Translate(0, bitmap.Height);
                        surface.Scale(1, -1);
                        surface.DrawBitmap(bitmap, 0, 0);
                    }
                    return rotated;
                }
                else
                {
                    using (var surface = new SKCanvas(rotated)) //mirror X
                    {
                        surface.Translate(bitmap.Width, 0);
                        surface.Scale(-1, 1);
                        surface.DrawBitmap(bitmap, 0, 0);
                    }
                    return rotated;
                }

            default:
                Debug.WriteLine($"[STILL CAPTURE] Unexpected rotation {finalRotation}°, returning original");
                return bitmap;
        }
    }

    /// <summary>
    /// Decodes an encoded still into a bitmap as stored (sensor orientation, no EXIF transform),
    /// like UIImage.ToSKImage did, without its intermediate image copy.
    /// </summary>
    private static SKBitmap DecodeStill(NSData data)
    {
        using var source = CGImageSource.FromData(data);
        using var cg = source?.CreateImage(0, (CGImageOptions)null);
        if (cg == null)
            throw new InvalidOperationException("Could not decode the captured photo");

        var info = new SKImageInfo((int)cg.Width, (int)cg.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        using (var colorSpace = CGColorSpace.CreateDeviceRGB())
        using (var context = new CGBitmapContext(bitmap.GetPixels(), info.Width, info.Height, 8, info.RowBytes,
                   colorSpace, CGBitmapFlags.ByteOrder32Big | CGBitmapFlags.PremultipliedLast))
        {
            context.DrawImage(new CGRect(0, 0, info.Width, info.Height), cg);
        }

        return bitmap;
    }

    public void TakePicture()
    {
        if (_isCapturingStill || _photoOutput == null)
        {
            // report it, or TakePicture never completes
            StillImageCaptureFailed?.Invoke(new InvalidOperationException(_photoOutput == null
                ? "the camera is off"
                : "a picture is already being taken"));
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                if (!await WaitForLivePicture())
                {
                    StillImageCaptureFailed?.Invoke(new InvalidOperationException("the camera is off"));
                    return;
                }

                _isCapturingStill = true;

                var status = await PHPhotoLibrary.RequestAuthorizationAsync(PHAccessLevel.ReadWrite);
                if (status != PHAuthorizationStatus.Authorized && status != PHAuthorizationStatus.Limited)
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Photo library access denied. Status: {status}");
                    StillImageCaptureFailed?.Invoke(new UnauthorizedAccessException($"Photo library access denied. Status: {status}"));
                    return;
                }

                var cameraPosition = false
                    ? AVCaptureDevicePosition.Front
                    : AVCaptureDevicePosition.Back;
                var deviceRotation = FormsControl.DeviceRotation;

                // the output keeps the delegate weakly: held here until the shot is back
                var captureDelegate = new PhotoCaptureDelegate();
                _pendingPhoto = captureDelegate;
                _photoOutput.CapturePhoto(CreatePhotoSettings(), captureDelegate);
                using var jpegData = await captureDelegate.Task;
                GC.KeepAlive(captureDelegate);

                using var image = CIImage.FromData(jpegData);

                //get metadata
                var metaData = image.Properties.Dictionary.MutableCopy() as NSMutableDictionary;
                var orientation = metaData["Orientation"].ToString().ToInteger();
                var props = image.Properties;

#if DEBUG
                var exif = image.Properties.Exif;
                foreach (var key in exif.Dictionary.Keys)
                {
                    Debug.WriteLine($"{key}: {exif.Dictionary[key]}");
                }
#endif

                // sensor-native pixels (the EXIF orientation is not applied, rotation follows below),
                // decoded once straight into the bitmap: a 48 MP shot is ~195 MB per copy
                using var bitmap = DecodeStill(jpegData);
                Console.WriteLine($"[NativeCameraiOS] Photo {bitmap.Width}x{bitmap.Height}, {jpegData.Length / 1024} KB");

                // Default false saves selfie stills as seen in preview.
                // True mirrors them back to the non-preview orientation.
                var mirrorX = !FormsControl.MirrorSavedSelfiePhoto &&
                              (FormsControl.CameraDevice?.Position ?? FormsControl.Facing) == CameraPosition.Selfie;

                using var skBitmap = HandleOrientationForStillCapture(bitmap, (double)CurrentRotation, deviceRotation, mirrorX);

                skBitmap.SetImmutable();
                var skImage = SKImage.FromBitmap(skBitmap); // immutable: shares the pixels, no copy

                var newExif = 1;

                Debug.WriteLine($"[CAPTURED] {cameraPosition}  exif {orientation} => {newExif} for {FormsControl.DeviceRotation}, {CurrentRotation}");

                var capturedImage = new CapturedImage()
                {
                    DeviceRotation = FormsControl.DeviceRotation,
                    Facing = FormsControl.CameraDevice?.Position ?? FormsControl.Facing,
                    Time = DateTime.UtcNow,
                    Image = skImage,
                    Rotation = 0, //we already applied rotation
                    Meta = Metadata.CreateMetadataFromProperties(props, metaData)
                };

                capturedImage.Meta.Orientation = newExif;
                FormsControl.CameraDevice.Meta.Orientation = newExif;

                // when the shot was taken, local time as EXIF stores it (the offset is written with it)
                var taken = capturedImage.Meta.DateTimeOriginal ?? DateTime.Now;
                capturedImage.Meta.DateTimeOriginal = taken;
                capturedImage.Meta.DateTimeDigitized ??= taken;

                MainThread.BeginInvokeOnMainThread(() =>
                {
                    StillImageCaptureSuccess?.Invoke(capturedImage);
                });
            }
            catch (Exception e)
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    StillImageCaptureFailed?.Invoke(e);
                });
            }
            finally
            {
                _pendingPhoto = null;
                _isCapturingStill = false;
            }
        });
    }


    public (SKImage Image, int Rotation, bool Flip) GetRawPreviewImage()
    {
        // CRITICAL: Copy references quickly under lock, then release lock before expensive operations!
        // Otherwise camera thread blocks waiting for lock while we copy megabytes of data
        int width, height, bytesPerRow, rotation;
        bool flip;
        byte[] pixelData;

        lock (_lockRawFrame)
        {
            if (_latestRawFrame == null)
                return (null, 0, false);

            // Quick copy of references/values - lock held for microseconds
            width = _latestRawFrame.Width;
            height = _latestRawFrame.Height;
            bytesPerRow = _latestRawFrame.BytesPerRow;
            rotation = (int)_latestRawFrame.CurrentRotation;
            flip = _latestRawFrame.Facing == CameraPosition.Selfie;
            pixelData = _latestRawFrame.PixelData;
        }
        // Lock released! Camera thread can now proceed

        try
        {
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

            // Expensive data copy happens OUTSIDE lock - no contention!
            using var data = SKData.CreateCopy(pixelData);
            var image = SKImage.FromPixels(info, data, bytesPerRow);

            return (image, rotation, flip);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[NativeCameraiOS] GetRawPreviewImage error: {e}");
            return (null, 0, false);
        }
    }

    public (SKImage Image, int Rotation, bool Flip) GetRawFullImage()
    {
        // Must hold lock during entire copy to prevent camera from overwriting buffer mid-copy
        lock (_lockRecordingFrame)
        {
            if (_latestRecordingFrame == null || _latestRecordingFrame.PixelData == null)
                return (null, 0, false);

            try
            {
                var width = _latestRecordingFrame.Width;
                var height = _latestRecordingFrame.Height;
                var bytesPerRow = _latestRecordingFrame.BytesPerRow;
                var rotation = (int)_latestRecordingFrame.CurrentRotation;
                var flip = _latestRecordingFrame.Facing == CameraPosition.Selfie;
                var pixelData = _latestRecordingFrame.PixelData;

                var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

                // Copy happens under lock - safe from camera overwrites
                using var data = SKData.CreateCopy(pixelData);
                var image = SKImage.FromPixels(info, data, bytesPerRow);

                return (image, rotation, flip);
            }
            catch (Exception e)
            {
                Console.WriteLine($"[NativeCameraiOS] GetRawFullImage error: {e}");
                return (null, 0, false);
            }
        }
    }

    public SKImage GetPreviewImage()
    {
        // First check if we have a ready preview
        lock (_lockPreview)
        {
            if (_preview != null)
            {
                var get = _preview;
                _preview = null;

                if (_kill == get)
                {
                    _kill = null;
                }
                return get.Image;
            }
        }

        // CRITICAL: Copy references quickly under lock, then release before expensive operations!
        int width, height, bytesPerRow;
        double rotation;
        bool flip;
        byte[] pixelData;

        lock (_lockRawFrame)
        {
            if (_latestRawFrame == null)
                return null;

            // Quick copy of references/values - lock held for microseconds
            width = _latestRawFrame.Width;
            height = _latestRawFrame.Height;
            bytesPerRow = _latestRawFrame.BytesPerRow;
            rotation = (double)_latestRawFrame.CurrentRotation;
            flip = _latestRawFrame.Facing == CameraPosition.Selfie;
            pixelData = _latestRawFrame.PixelData;
        }
        // Lock released! Camera thread can now proceed

        try
        {
            return RotateIntoPooledImage(
                pixelData, width, height, bytesPerRow,
                rotation, flip);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[NativeCameraiOS] GetPreviewImage error: {e}");
            return null;
        }
    }

    public bool HasBufferedPreviewFrame()
    {
        lock (_lockPreview)
        {
            if (_preview != null && _preview.Image != null)
            {
                return true;
            }
        }

        lock (_lockRawFrame)
        {
            return _latestRawFrame != null;
        }
    }

    internal void ClearBufferedPreviewFrame()
    {
        lock (_lockPreview)
        {
            var preview = _preview;
            _preview = null;
            preview?.Dispose();

            _kill?.Dispose();
            _kill = null;
        }

        lock (_lockRawFrame)
        {
            if (_latestRawFrame != null)
            {
                _latestRawFrame.PixelData = null;
                _rawFrameDataPool.Enqueue(_latestRawFrame);
                _latestRawFrame = null;
            }
        }
    }

    private bool ShouldGeneratePreviewFrame()
    {
        return true;

        if (FormsControl.IsRecording || FormsControl.IsPreRecording)
        {
            return true;
        }

        lock (_lockPreview)
        {
            return _preview == null;
        }
    }

    public SKImage GetRecordingImage()
    {
        int width, height, bytesPerRow;
        double rotation;
        bool flip;
        byte[] pixelData;

        lock (_lockRecordingFrame)
        {
            if (_latestRecordingFrame == null)
                return null;

            // Quick copy of references/values
            width = _latestRecordingFrame.Width;
            height = _latestRecordingFrame.Height;
            bytesPerRow = _latestRecordingFrame.BytesPerRow;
            rotation = (double)_latestRecordingFrame.CurrentRotation;
            flip = _latestRecordingFrame.Facing == CameraPosition.Selfie;
            pixelData = _latestRecordingFrame.PixelData;
        }

        try
        {
            return RotateIntoPooledImage(
                pixelData, width, height, bytesPerRow,
                rotation, flip);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[NativeCameraiOS] GetRecordingImage error: {e}");
            return null;
        }
    }

    /// <summary>
    /// Saves JPEG stream to iOS Photos gallery and returns the assets-library URL
    /// </summary>
    /// <param name="stream">Image stream</param>
    /// <param name="filename">Original filename</param>
    /// <param name="cameraSavedRotation">Camera rotation</param>
    /// <param name="meta">Image metadata</param>
    /// <param name="album">Album name (optional)</param>
    /// <returns>assets-library:// URL to reference the saved photo</returns>
    public async Task<string> SaveJpgStreamToGallery(Stream stream, string filename, Metadata meta, string album)
    {
        try
        {
            using var data = NSData.FromStream(stream); // the whole JPEG: released with the save, not by the collector

            // Photos re-serializes EXIF when it ingests raw data and drops everything stored out of
            // line (make, model, lens, exposure). Handing it a file URL instead makes it keep the
            // JPEG, and its metadata, byte for byte.
            var extension = Path.GetExtension(filename);
            if (string.IsNullOrEmpty(extension))
                extension = ".jpg";
            var tempFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + extension);
            NSUrl tempUrl = null;
            try
            {
                data.Save(tempFile, true);
                tempUrl = NSUrl.FromFilename(tempFile);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SaveJpgStreamToGallery] Could not stage {tempFile}: {ex.Message}");
            }

            // Find or create album BEFORE PerformChanges to avoid nested calls/deadlock
            PHAssetCollection albumCollection = null;
            if (!string.IsNullOrEmpty(album))
            {
                albumCollection = await FindOrCreateAlbumAsync(album);
            }

            var tcs = new TaskCompletionSource<string>();
            string assetId = null;

            Console.WriteLine($"[SaveJpgStreamToGallery] Calling PerformChanges...");
            PHPhotoLibrary.SharedPhotoLibrary.PerformChanges(() =>
            {
                var options = new PHAssetResourceCreationOptions
                {
                    OriginalFilename = filename
                };
                var creationRequest = PHAssetCreationRequest.CreationRequestForAsset();
                if (tempUrl != null)
                {
                    creationRequest.AddResource(PHAssetResourceType.Photo, tempUrl, options);
                }
                else
                {
                    creationRequest.AddResource(PHAssetResourceType.Photo, data, options);
                }

                // Add to album if we found/created it
                if (albumCollection != null)
                {
                    var albumChangeRequest = PHAssetCollectionChangeRequest.ChangeRequest(albumCollection);
                    albumChangeRequest?.AddAssets(new PHObject[] { creationRequest.PlaceholderForCreatedAsset });
                }

                // Get the placeholder for the asset being created
                var placeholder = creationRequest.PlaceholderForCreatedAsset;
                if (placeholder != null)
                {
                    assetId = placeholder.LocalIdentifier;
                }
            }, (success, error) =>
            {
                if (!success)
                {
                    tcs.TrySetResult(null);
                }
                else
                {
                    var resultUrl = !string.IsNullOrEmpty(assetId) ? $"assets-library://asset/asset.JPG?id={assetId}" : "success";
                    tcs.TrySetResult(resultUrl);
                }
            });

            var result = await tcs.Task;

            try
            {
                if (File.Exists(tempFile))
                    File.Delete(tempFile);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SaveJpgStreamToGallery] Could not remove {tempFile}: {ex.Message}");
            }

            return result;
        }
        catch (Exception e)
        {
            Console.WriteLine($"SaveJpgStreamToGallery error: {e}");
            return null;
        }
    }

    /// <summary>
    /// Finds existing album or creates new one (async version to avoid deadlock)
    /// </summary>
    /// <param name="albumName">Album name</param>
    /// <returns>PHAssetCollection for the album</returns>
    private async Task<PHAssetCollection> FindOrCreateAlbumAsync(string albumName)
    {
        try
        {
            // First try to find existing album
            var fetchOptions = new PHFetchOptions();
            fetchOptions.Predicate = NSPredicate.FromFormat($"title = '{albumName}'");
            var existingAlbums = PHAssetCollection.FetchAssetCollections(PHAssetCollectionType.Album, PHAssetCollectionSubtype.Any, fetchOptions);

            if (existingAlbums.Count > 0)
            {
                Console.WriteLine($"[FindOrCreateAlbumAsync] Found existing album: {albumName}");
                return existingAlbums.FirstObject as PHAssetCollection;
            }

            // Create new album if not found
            Console.WriteLine($"[FindOrCreateAlbumAsync] Creating new album: {albumName}");
            var tcs = new TaskCompletionSource<string>();
            string albumIdentifier = null;

            PHPhotoLibrary.SharedPhotoLibrary.PerformChanges(() =>
            {
                var createRequest = PHAssetCollectionChangeRequest.CreateAssetCollection(albumName);
                albumIdentifier = createRequest.PlaceholderForCreatedAssetCollection.LocalIdentifier;
                Console.WriteLine($"[FindOrCreateAlbumAsync] Album created with identifier: {albumIdentifier}");
            }, (success, error) =>
            {
                if (!success)
                {
                    Console.WriteLine($"[FindOrCreateAlbumAsync] Failed to create album '{albumName}': {error}");
                    tcs.TrySetResult(null);
                }
                else
                {
                    tcs.TrySetResult(albumIdentifier);
                }
            });

            // Wait for creation to complete
            var resultId = await tcs.Task;

            if (!string.IsNullOrEmpty(resultId))
            {
                // Fetch the created album
                var newFetchOptions = new PHFetchOptions();
                newFetchOptions.Predicate = NSPredicate.FromFormat($"title = '{albumName}'");
                var newAlbums = PHAssetCollection.FetchAssetCollections(PHAssetCollectionType.Album, PHAssetCollectionSubtype.Any, newFetchOptions);
                var album = newAlbums.FirstObject as PHAssetCollection;
                Console.WriteLine($"[FindOrCreateAlbumAsync] Album created successfully: {album?.LocalizedTitle}");
                return album;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FindOrCreateAlbumAsync] Error finding/creating album '{albumName}': {ex}");
        }

        return null;
    }

    /// <summary>
    /// Finds existing album or creates new one
    /// </summary>
    /// <param name="albumName">Album name</param>
    /// <returns>PHAssetCollection for the album</returns>
    private PHAssetCollection FindOrCreateAlbum(string albumName)
    {
        try
        {
            // First try to find existing album
            var fetchOptions = new PHFetchOptions();
            fetchOptions.Predicate = NSPredicate.FromFormat($"title = '{albumName}'");
            var existingAlbums = PHAssetCollection.FetchAssetCollections(PHAssetCollectionType.Album, PHAssetCollectionSubtype.Any, fetchOptions);

            if (existingAlbums.Count > 0)
            {
                return existingAlbums.FirstObject as PHAssetCollection;
            }

            // Create new album if not found
            string albumIdentifier = null;
            bool createComplete = false;

            PHPhotoLibrary.SharedPhotoLibrary.PerformChanges(() =>
            {
                var createRequest = PHAssetCollectionChangeRequest.CreateAssetCollection(albumName);
                albumIdentifier = createRequest.PlaceholderForCreatedAssetCollection.LocalIdentifier;
            }, (success, error) =>
            {
                if (!success)
                {
                    Console.WriteLine($"Failed to create album '{albumName}': {error}");
                }
                createComplete = true;
            });

            // Wait for creation to complete
            while (!createComplete)
            {
                Task.Delay(10).Wait();
            }

            if (!string.IsNullOrEmpty(albumIdentifier))
            {
                // Fetch the created album by identifier - need correct API here
                // For now, search by name again as workaround
                var newFetchOptions = new PHFetchOptions();
                newFetchOptions.Predicate = NSPredicate.FromFormat($"title = '{albumName}'");
                var newAlbums = PHAssetCollection.FetchAssetCollections(PHAssetCollectionType.Album, PHAssetCollectionSubtype.Any, newFetchOptions);
                return newAlbums.FirstObject as PHAssetCollection;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error finding/creating album '{albumName}': {ex}");
        }

        return null;
    }
    /// <summary>
    /// Trims identifier to remove unwanted suffixes
    /// </summary>
    /// <param name="identifier">Full identifier</param>
    /// <returns>Trimmed identifier</returns>
    private static string TrimIdentifier(string identifier)
    {
        var index = identifier.IndexOf('/');
        return index >= 0 ? identifier.Substring(0, index) : identifier;
    }


    #endregion

    /// <summary>
    /// Gets current live exposure settings from AVCaptureDevice in auto exposure mode
    /// These properties update dynamically as the camera adjusts exposure automatically
    /// </summary>
    private (float iso, float aperture, float shutterSpeed) GetLiveExposureSettings()
    {
        if (CaptureDevice == null)
            return (100f, 1.8f, 1f / 60f);

        try
        {
            // These properties are observable and change dynamically in auto exposure mode
            var currentISO = CaptureDevice.ISO;                          // Real-time ISO
            var currentAperture = CaptureDevice.LensAperture;            // Fixed on iPhone (f/1.8, f/2.8, etc)
            var exposureDuration = CaptureDevice.ExposureDuration;       // Real-time shutter speed
            var currentShutter = (float)exposureDuration.Seconds;

            return (currentISO, currentAperture, currentShutter);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[iOS Exposure Error] {ex.Message}");
            return (100f, 1.8f, 1f / 60f);
        }
    }

    // Pixel buffer pool — pre-pinned buffers for Metal texture readback (see PixelBuffer class)
    private readonly System.Collections.Concurrent.ConcurrentQueue<PixelBuffer> _pixelBufferPool = new();
    private const int MaxPixelBuffers = 4;

    // CFRetain to keep CVPixelBuffer alive after camera callback returns
    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFRetain(IntPtr cf);

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);

    private Thread _recordingThread;
    private volatile bool _stopRecordingThread;
    private readonly object _lockRecordingSignal = new();
    private volatile bool _hasNewRecordingFrame;

    private void StartRecordingThread()
    {
        if (_recordingThread != null)
            return;

        _stopRecordingThread = false;
        _recordingThread = new Thread(RecordingLoop)
        {
            IsBackground = true,
            Name = "CameraRecordingProcessor",
            Priority = ThreadPriority.Normal
        };
        _recordingThread.Start();
        System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] Recording thread started");
    }

    private void StopRecordingThread()
    {
        _stopRecordingThread = true;
        lock (_lockRecordingSignal)
        {
            Monitor.PulseAll(_lockRecordingSignal);
        }

        if (_recordingThread != null)
        {
            _recordingThread.Join(500);
            _recordingThread = null;
        }
        System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] Recording thread stopped");
    }

    private void RecordingLoop()
    {
        while (!_stopRecordingThread)
        {
            lock (_lockRecordingSignal)
            {
                // Short timeout (8ms) - if pulse missed, max 1/4 frame delay at 30fps
                while (!_hasNewRecordingFrame && !_stopRecordingThread)
                {
                    Monitor.Wait(_lockRecordingSignal, 8);
                }

                if (_stopRecordingThread) break;

                _hasNewRecordingFrame = false;
            }

            try
            {
                // the frame is drawn and flushed through Skia's Metal backend synchronously on this thread,
                // and Metal returns its objects autoreleased: without a pool per frame they are never released
                using var pool = new NSAutoreleasePool();
                RecordingFrameAvailable?.Invoke();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NativeCameraiOS] Recording event error: {ex}");
            }
        }
    }

    /// <summary>
    /// Start the frame processing thread. Call this when camera starts.
    /// </summary>
    private void StartFrameProcessingThread()
    {
        StartRecordingThread();

        if (_frameProcessingThread != null)
            return;

        _stopProcessingThread = false;
        _frameProcessingThread = new Thread(FrameProcessingLoop)
        {
            IsBackground = true,
            Name = "CameraFrameProcessor",
            Priority = ThreadPriority.AboveNormal
        };
        _frameProcessingThread.Start();
        System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] Frame processing thread started");
    }

    /// <summary>
    /// Stop the frame processing thread. Call this when camera stops.
    /// </summary>
    private void StopFrameProcessingThread()
    {
        StopRecordingThread();

        _stopProcessingThread = true;

        // Wake up the thread if it's waiting
        lock (_lockPendingBuffer)
        {
            Monitor.PulseAll(_lockPendingBuffer);
        }

        // Wait for thread to finish (with timeout)
        if (_frameProcessingThread != null)
        {
            _frameProcessingThread.Join(500);
            _frameProcessingThread = null;
        }

        // Reset frame flag
        lock (_lockPendingBuffer)
        {
            _hasNewFrame = false;
        }

        // Clean up Metal preview texture (will be recreated on next start)
        ResetPreviewTexture();

        // Reset Metal scaler so it is freshly initialized on next start
        // (avoids stale GPU resources after background/resume)
        DisposeMetalScaler();

        System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] Frame processing thread stopped");
    }

    /// <summary>
    /// Reset the preview texture so it will be recreated on next camera frame.
    /// Call this when camera format changes, recording starts/stops, etc.
    /// </summary>
    private void ResetPreviewTexture()
    {
        lock (_lockPreviewTexture)
        {
            _previewTexture = null;
            _previewTextureWidth = 0;
            _previewTextureHeight = 0;
            _previewTextureSurface = 0;
            _surfaceTextures.Clear();
            _framesSinceStart = 0;
            Volatile.Write(ref _underexposedAt, 0);
        Volatile.Write(ref _framesResetAt, Environment.TickCount64);
        }
        // Flush texture cache to release memory
        _previewTextureCache?.Flush(CVOptionFlags.None);
        System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] Preview texture reset");
    }

    #region CODE DETECTION

    static readonly (CameraCodeTypes Code, AVMetadataObjectType Native)[] CodeTypeMap =
    {
        (CameraCodeTypes.Qr, AVMetadataObjectType.QRCode),
        (CameraCodeTypes.Aztec, AVMetadataObjectType.AztecCode),
        (CameraCodeTypes.DataMatrix, AVMetadataObjectType.DataMatrixCode),
        (CameraCodeTypes.Pdf417, AVMetadataObjectType.PDF417Code),
        (CameraCodeTypes.Ean13, AVMetadataObjectType.EAN13Code),
        (CameraCodeTypes.Ean8, AVMetadataObjectType.EAN8Code),
        (CameraCodeTypes.Code128, AVMetadataObjectType.Code128Code),
        (CameraCodeTypes.Code39, AVMetadataObjectType.Code39Code),
    };

    /// <summary>
    /// Adds the metadata output for FormsControl.CodeDetection. Called by SetupHardware inside the
    /// session configuration, after the input is added: available types are known only then.
    /// Never fatal, the camera works without it.
    /// </summary>
    void SetupCodeDetection()
    {
        var requested = FormsControl.CodeDetection;
        if (requested == CameraCodeTypes.None)
            return;

        try
        {
            _metadataOutput ??= new AVCaptureMetadataOutput();
            if (!_session.CanAddOutput(_metadataOutput))
            {
                Console.WriteLine("[NativeCameraiOS] Could not add metadata output to the session");
                return;
            }

            _session.AddOutput(_metadataOutput);
            _metadataOutputQueue ??= new DispatchQueue("MetadataOutput", false);
            _metadataOutput.SetDelegate(this, _metadataOutputQueue);

            var types = AVMetadataObjectType.None;
            foreach (var (code, native) in CodeTypeMap)
            {
                if ((requested & code) != 0)
                    types |= native;
            }

            // setting a type the device does not offer throws an ObjC exception
            types &= _metadataOutput.AvailableMetadataObjectTypes;
            if (types == AVMetadataObjectType.None)
            {
                _session.RemoveOutput(_metadataOutput);
                return;
            }

            _metadataOutput.MetadataObjectTypes = types;
        }
        catch (Exception e)
        {
            Console.WriteLine($"[NativeCameraiOS] Code detection setup error: {e}");
        }
    }

    [Export("captureOutput:didOutputMetadataObjects:fromConnection:")]
    public void DidOutputMetadataObjects(AVCaptureMetadataOutput captureOutput, AVMetadataObject[] metadataObjects, AVCaptureConnection connection)
    {
        try
        {
            var control = FormsControl;
            if (control == null || State != CameraProcessorState.Enabled || !control.HasCodesDetectedSubscribers)
                return;

            // same orientation + mirror the preview dispatch applies in FrameProcessingLoop
            var rotation = (int)CurrentRotation;
            var mirror = (control.CameraDevice?.Position ?? control.Facing) == CameraPosition.Selfie;

            List<DetectedCode> codes = null;
            foreach (var item in metadataObjects)
            {
                if (item is not AVMetadataMachineReadableCodeObject readable)
                    continue;

                var value = readable.StringValue;
                if (value == null)
                    continue;

                var type = CameraCodeTypes.None;
                var native = readable.Type;
                foreach (var (code, mapped) in CodeTypeMap)
                {
                    if (mapped == native)
                    {
                        type = code;
                        break;
                    }
                }

                // corners come normalized in the unrotated sensor frame
                var corners = readable.Corners;
                var points = new SKPoint[corners.Length];
                for (int i = 0; i < corners.Length; i++)
                {
                    points[i] = MetalPreviewScaler.SensorToPreview((float)corners[i].X, (float)corners[i].Y, rotation, mirror);
                }

                codes ??= new List<DetectedCode>(metadataObjects.Length);
                codes.Add(new DetectedCode(value, type, points));
            }

            if (codes == null)
            {
                if (_codesReported)
                {
                    _codesReported = false;
                    control.RaiseCodesDetected(Array.Empty<DetectedCode>());
                }
                return;
            }

            _codesReported = true;
            control.RaiseCodesDetected(codes);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[NativeCameraiOS] Code detection error: {e}");
        }
        finally
        {
            foreach (var item in metadataObjects)
            {
                item.Dispose();
            }
        }
    }

    #endregion

    [Export("captureOutput:didOutputSampleBuffer:fromConnection:")]
    public void DidOutputSampleBuffer(AVCaptureOutput captureOutput, CMSampleBuffer sampleBuffer, AVCaptureConnection connection)
    {
        // Audio Path
        if (captureOutput == _audioDataOutput)
        {
            if (_isAudioCapturing)
            {
                ProcessAudioSample(sampleBuffer);
            }
            sampleBuffer.Dispose();
            return;
        }

        // Count ALL incoming frames for raw FPS calculation (before any filtering)
        _rawFrameCount++;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_rawFrameLastReportTime == 0)
        {
            _rawFrameLastReportTime = now;
        }
        else
        {
            var elapsedTicks = now - _rawFrameLastReportTime;
            var elapsedSeconds = (double)elapsedTicks / System.Diagnostics.Stopwatch.Frequency;
            if (elapsedSeconds >= 1.0)
            {
                _rawFrameFps = _rawFrameCount / elapsedSeconds;
                _rawFrameCount = 0;
                _rawFrameLastReportTime = now;
            }
        }

        if (FormsControl == null || _isCapturingStill || State != CameraProcessorState.Enabled)
        {
            // released now, not at GC: a held buffer stays out of the camera's pool
            sampleBuffer?.Dispose();
            return;
        }

        // Start processing thread if not running
        if (_frameProcessingThread == null)
        {
            StartFrameProcessingThread();
        }

        // RECORDING PATH: Call full-res callback if set (for video encoding)
        Action<CVPixelBuffer, long> recordingCallback;
        lock (_lockFullResCallback)
        {
            recordingCallback = _fullResFrameCallback;
        }

        CVPixelBuffer pixelBuffer = null;
        try
        {
            // ============================================================
            // Create a Metal texture ONCE per surface, then do NOTHING!
            // The texture auto-updates because camera reuses IOSurface pool.
            // ============================================================
            // The camera keeps writing into the buffer that was wrapped, so the wrap is made once. Not on every
            // camera: the Mac's FaceTime HD camera hands its first frame in a buffer of its own (black) and every
            // later frame in another one, so a texture wrapped from frame 1 froze the preview on that black frame
            // until a restart happened to start on the reused buffer (Mac Catalyst, 2026-11-19). The buffer is
            // compared by handle, no allocation per frame; another one is wrapped again.
            var frameBuffer = RewrapOnBufferChange && sampleBuffer.Handle != IntPtr.Zero ? CMSampleBufferGetImageBuffer(sampleBuffer.Handle) : IntPtr.Zero;
            uint surface = 0;
            if (!RewrapOnBufferChange && sampleBuffer.Handle != IntPtr.Zero)
            {
                var image = CMSampleBufferGetImageBuffer(sampleBuffer.Handle);
                var surfaceRef = image == IntPtr.Zero ? IntPtr.Zero : CVPixelBufferGetIOSurface(image);
                if (surfaceRef != IntPtr.Zero)
                    surface = IOSurfaceGetID(surfaceRef);
            }

            if (_previewTexture == null //our lill trick we wrap (create _previewTexture) only once, then camera writes directly to it
                || frameBuffer != IntPtr.Zero && frameBuffer != _previewTextureBuffer
                || !UseSurfaceTexture(surface))
            {
                // FIRST FRAME ONLY: Create texture cache and texture
                pixelBuffer = sampleBuffer.GetImageBuffer() as CVPixelBuffer;
                if (pixelBuffer == null)
                    return;

                pixelBuffer.Lock(CVPixelBufferLock.None);
                try
                {
                    // Initialize Metal device and texture cache
                    if (_metalDevice == null)
                    {
                        _metalDevice = MTLDevice.SystemDefault;
                        if (_metalDevice == null)
                        {
                            System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] No Metal device!");
                            return;
                        }
                    }

                    if (RewrapOnBufferChange && _gpuDoneEvent == null)
                    {
                        _gpuDoneEvent = _metalDevice.CreateSharedEvent();
                    }

                    if (_previewTextureCache == null)
                    {
                        _previewTextureCache = new CVMetalTextureCache(_metalDevice);
                        if (_previewTextureCache == null)
                        {
                            System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] Failed to create texture cache!");
                            return;
                        }
                    }

                    // Create Metal texture from pixel buffer (zero-copy!)
                    var width = pixelBuffer.Width;
                    var height = pixelBuffer.Height;
                    var cvTexture = _previewTextureCache.TextureFromImage(
                        pixelBuffer,
                        MTLPixelFormat.BGRA8Unorm,
                        width,
                        height,
                        0,
                        out CVReturn error);

                    if (error != CVReturn.Success || cvTexture == null)
                    {
                        System.Diagnostics.Debug.WriteLine($"[NativeCameraiOS] TextureFromImage failed: {error}");
                        return;
                    }

                    ulong retireFence = 0;
                    lock (_lockPreviewTexture)
                    {
                        _previewTexture = cvTexture.Texture;
                        _previewTextureWidth = (int)width;
                        _previewTextureHeight = (int)height;
                        retireFence = _gpuTicket; // every reader that could hold the replaced texture has a ticket <= this
                        if (surface != 0)
                        {
                            _previewTextureSurface = surface;
                            _surfaceTextures.Add((surface, _previewTexture));
                        }
                    }
                    if (RewrapOnBufferChange)
                    {
                        // A wrapped buffer stays out of the camera's pool while its wrapper or the cache hold it, so
                        // replaced wrappers are released as soon as the GPU is done with them, not at GC, or the pool
                        // runs dry and the frames stop (Mac, measured: after 12 frames). Never the texture object:
                        // a texture disposed under a running dispatch aborts the app (1.10.9.13 on an iPhone).
                        _previewTextureBuffer = frameBuffer;
                        if (_previewCvTexture != null)
                            _retiredCvTextures.Add((_previewCvTexture, retireFence));
                        _previewCvTexture = cvTexture;
                        ReleaseRetiredCvTextures();
                    }
                    else
                    {
                        // The texture keeps its surface alive by itself. The wrapper is released now, not at GC: until
                        // then the camera cannot write into this surface again and goes on in other ones.
                        cvTexture.Dispose();
                        _previewTextureCache.Flush(CVOptionFlags.None);
                    }

                    System.Diagnostics.Debug.WriteLine($"[NativeCameraiOS] Metal texture created ONCE: {width}x{height}");

                    // Recording callback for first frame
                    if (recordingCallback != null)
                    {
                        var presentationTime = sampleBuffer.PresentationTimeStamp;
                        long timestampNs = (long)(presentationTime.Seconds * 1_000_000_000);
                        try { recordingCallback(pixelBuffer, timestampNs); } catch { }
                    }
                }
                finally
                {
                    pixelBuffer.Unlock(CVPixelBufferLock.None);

                    // GetImageBuffer() wraps with a retain of its own (owns: false); the texture keeps the surface
                    // now, and a wrapper left to GC holds the buffer out of the camera's pool
                    pixelBuffer.Dispose();
                    pixelBuffer = null;
                }
            }
            else
            {
                // SUBSEQUENT FRAMES: Just signal new frame - texture auto-updates!
                // Recording callback still needs the buffer
                if (recordingCallback != null)
                {
                    pixelBuffer = sampleBuffer.GetImageBuffer() as CVPixelBuffer;
                    if (pixelBuffer != null)
                    {
                        var presentationTime = sampleBuffer.PresentationTimeStamp;
                        long timestampNs = (long)(presentationTime.Seconds * 1_000_000_000);
                        try { recordingCallback(pixelBuffer, timestampNs); } catch { }
                    }
                }
            }

            // only while a new start settles
            var frameAt = Environment.TickCount64;
            if (frameAt - Volatile.Read(ref _framesResetAt) < 2000 && !IsPictureExposed())
                Volatile.Write(ref _underexposedAt, frameAt);

            if (_framesSinceStart < LiveFrame && ++_framesSinceStart == LiveFrame)
                FormsControl?.OnCameraPictureLive();

            // Signal preview thread that new frame data is available in texture
            lock (_lockPendingBuffer)
            {
                _hasNewFrame = true;
                Monitor.Pulse(_lockPendingBuffer);
            }
        }
        catch (Exception e)
        {
            Console.WriteLine($"[NativeCameraiOS] DidOutputSampleBuffer error: {e}");
        }
        finally
        {
            // pixelBuffer is a BORROWED reference from sampleBuffer.GetImageBuffer() — no extra retain.
            // Disposing sampleBuffer releases the underlying CVImageBuffer, so calling
            // pixelBuffer.Dispose() here would over-release (potential double-free / crash).
            sampleBuffer?.Dispose();
        }
    }

    private void ProcessAudioSample(CMSampleBuffer sampleBuffer)
    {
        if (SampleAvailable == null) return;

        try
        {
            using (var blockBuffer = sampleBuffer.GetDataBuffer())
            {
                if (blockBuffer == null) return;

                int length = (int)blockBuffer.DataLength;
                byte[] data = new byte[length];

                unsafe
                {
                    fixed (byte* p = data)
                    {
                        blockBuffer.CopyDataBytes(0, (uint)length, (IntPtr)p);
                    }
                }

                long timestampNs = (long)(sampleBuffer.PresentationTimeStamp.Seconds * 1_000_000_000.0);

                var sample = new AudioSample
                {
                    Data = data,
                    TimestampNs = timestampNs,
                    SampleRate = SampleRate,
                    Channels = Channels,
                    BitDepth = BitDepth
                };

                SampleAvailable?.Invoke(this, sample);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera] Audio processing error: {ex}");
        }
    }

    /// <summary>
    /// Frame processing loop - reads from Metal texture (created ONCE) for preview.
    /// </summary>
    private void FrameProcessingLoop()
    {
        System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] Frame processing loop started");

        while (!_stopProcessingThread)
        {
            // Wait for new frame signal
            lock (_lockPendingBuffer)
            {
                while (!_hasNewFrame && !_stopProcessingThread)
                {
                    Monitor.Wait(_lockPendingBuffer, 100);
                }

                if (_stopProcessingThread)
                    break;

                _hasNewFrame = false;
            }

            // Get texture reference (thread-safe)
            IMTLTexture texture;
            int width, height;
            lock (_lockPreviewTexture)
            {
                texture = _previewTexture;
                width = _previewTextureWidth;
                height = _previewTextureHeight;
            }

            if (texture == null)
                continue;

            _processedFrameCount++;
            bool hasFrame = false;

            // React to GRContext recreation (background/resume). Reset Metal scaler so
            // ring textures are produced fresh and can be wrapped with the new context.
            if (System.Threading.Interlocked.CompareExchange(ref _grContextChangedFlag, 0, 1) == 1)
            {
                DisposeMetalScaler();
            }

            // Drain ObjC autoreleased objects each iteration (Metal API objects, CVMetalTexture wrappers, etc.)
            // Without this, autoreleased objects accumulate for the lifetime of the .NET thread.
            using var pool = new NSAutoreleasePool();

            try
            {
                // Signal recording thread — CaptureFrameCore uses zero-copy Metal texture
                // directly via SKImage.FromTexture, no GPU→CPU pixel copy needed here.
                if (FormsControl.IsRecording || FormsControl.IsPreRecording)
                {
                    lock (_lockRecordingSignal)
                    {
                        _hasNewRecordingFrame = true;
                        Monitor.Pulse(_lockRecordingSignal);
                    }

                    // During recording the encoder generates its own preview via
                    // TryAcquirePreviewImage — skip the native GPU→CPU readback here
                    // to avoid a redundant full-/scaled-res texture.GetBytes() per frame.
                    // This eliminates one entire GPU→CPU round-trip and cuts thermal load.
                    continue;
                }

                if (!ShouldGeneratePreviewFrame())
                {
                    continue;
                }

                // Determine output (display-oriented) dimensions. Sensor ships landscape; the
                // GPU ring dispatch applies rotation + selfie mirror in the shader so the output
                // texture is already correctly oriented for Skia to draw without another pass.
                int baseW = width;
                int baseH = height;
                bool needsScaling = FormsControl.CaptureMode == CaptureModeType.Video &&
                                   (width > _previewMaxWidth || height > _previewMaxHeight);
                if (needsScaling)
                {
                    float scale = Math.Min((float)_previewMaxWidth / width, (float)_previewMaxHeight / height);
                    baseW = ((int)(width * scale) / 2) * 2;
                    baseH = ((int)(height * scale) / 2) * 2;
                }

                int rotDegForDispatch = (int)CurrentRotation;
                bool rotatedQuarter = rotDegForDispatch == 90 || rotDegForDispatch == 270;
                int outW = rotatedQuarter ? baseH : baseW;
                int outH = rotatedQuarter ? baseW : baseH;

                var frameFacingForDispatch = FormsControl.CameraDevice?.Position ?? FormsControl.Facing;
                bool selfieMirror = frameFacingForDispatch == CameraPosition.Selfie;

                // Lazy init scaler — we reuse the same instance across frames. Only recreate when
                // sensor or scaled sensor dims change (not on rotation — that's shader-side).
                if (_metalScaler == null ||
                    _metalScaler.OutputWidth != baseW ||
                    _metalScaler.OutputHeight != baseH)
                {
                    DisposeMetalScaler();
                    _metalScaler = new MetalPreviewScaler();
                    if (!_metalScaler.Initialize(width, height, baseW, baseH))
                    {
                        _metalScaler.Dispose();
                        _metalScaler = null;
                    }
                }

                // another output size (the phone was turned): the scaler frees its textures and makes new ones
                if (_gpuPreviewTexture != null && (_gpuPreviewWidth != outW || _gpuPreviewHeight != outH))
                    ClearGpuPreview();

                IMTLTexture outTex = null;
                if (_metalScaler != null && _metalScaler.IsInitialized)
                {
                    if (RewrapOnBufferChange && _gpuDoneEvent != null)
                    {
                        // the texture is taken again with its ticket, under the lock the camera thread swaps it under
                        ulong ticket;
                        lock (_lockPreviewTexture)
                        {
                            texture = _previewTexture ?? texture;
                            ticket = ++_gpuTicket;
                        }
                        outTex = _metalScaler.DispatchScaleToRing(texture, rotDegForDispatch, selfieMirror, outW, outH,
                            completedEvent: _gpuDoneEvent, completedValue: ticket);
                        if (outTex == null)
                            _metalScaler.SignalAfterQueued(_gpuDoneEvent, ticket); // nothing was dispatched for it
                    }
                    else
                    {
                        outTex = _metalScaler.DispatchScaleToRing(texture, rotDegForDispatch, selfieMirror, outW, outH);
                    }
                }

                // Update camera metadata occasionally
                if (_processedFrameCount % 10 == 0)
                {
                    try
                    {
                        var (iso, aperture, shutterSpeed) = GetLiveExposureSettings();
                        FormsControl.CameraDevice.Meta.ISO = (int)iso;
                        FormsControl.CameraDevice.Meta.Aperture = aperture;
                        FormsControl.CameraDevice.Meta.Shutter = shutterSpeed;

                        if (!_cameraUnitInitialized)
                        {
                            _cameraUnitInitialized = true;
                            var unit = FormsControl.CameraDevice;
                            unit.PixelXDimension = width;
                            unit.PixelYDimension = height;

                            var formatInfo = _deviceInput?.Device?.ActiveFormat;
                            if (formatInfo != null)
                            {
                                unit.FieldOfView = formatInfo.VideoFieldOfView;
                            }
                        }
                    }
                    catch { }
                }

                switch ((int)CurrentRotation)
                {
                    case 90:
                        FormsControl.CameraDevice.Meta.Orientation = 6;
                        break;
                    case 270:
                        FormsControl.CameraDevice.Meta.Orientation = 8;
                        break;
                    case 180:
                        FormsControl.CameraDevice.Meta.Orientation = 3;
                        break;
                    default:
                        FormsControl.CameraDevice.Meta.Orientation = 1;
                        break;
                }

                var time = DateTime.UtcNow;
                var frameRotation = CurrentRotation;
                var frameFacing = FormsControl.CameraDevice?.Position ?? FormsControl.Facing;

                // GPU zero-copy preview: outTex from DispatchScaleToRing is already
                // correctly rotated and mirrored (shader-side). Store under lock for
                // GetPreviewImageGpu() on paint thread to wrap as SKImage.FromTexture.
                if (outTex != null)
                {
                    lock (_lockGpuPreview)
                    {
                        _gpuPreviewTexture = outTex;
                        _gpuPreviewWidth = outW;
                        _gpuPreviewHeight = outH;
                        _gpuPreviewFrameCounter++;
                    }
                    hasFrame = true;
                    // Required so SkiaCamera clears the post-recording-stop preview gate
                    // (was previously called via SetCapture; must fire here instead).
                    FormsControl.OnAppleNativePreviewFrameBuffered();
                }

                if (hasFrame)
                {
                    FormsControl.UpdatePreview();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NativeCameraiOS] Frame processing error: {ex}");
            }
        } // end while loop

        System.Diagnostics.Debug.WriteLine("[NativeCameraiOS] Frame processing loop exited");
    }

    CapturedImage _kill;

    void SetRawFrame(RawFrameData rawFrame)
    {
        lock (_lockRawFrame)
        {
            // Recycle old buffer if it exists
            if (_latestRawFrame != null)
            {
                // PixelData is a raw byte[] — not pooled as PixelBuffer
                // Return RawFrameData to pool instead of disposing
                _latestRawFrame.PixelData = null; // Clear reference before pooling
                _rawFrameDataPool.Enqueue(_latestRawFrame);
            }
            _latestRawFrame = rawFrame;
        }
    }

    void SetRecordingFrame(RawFrameData rawFrame)
    {
        lock (_lockRecordingFrame)
        {
            // Recycle old buffer if it exists
            if (_latestRecordingFrame != null)
            {
                if (_latestRecordingFrame.PixelData != null)
                {
                    _recordingPixelBufferPool.Enqueue(_latestRecordingFrame.PixelData);
                }
                // Return RawFrameData to pool instead of disposing
                _latestRecordingFrame.PixelData = null; // Clear reference before pooling
                _recordingFrameDataPool.Enqueue(_latestRecordingFrame);
            }
            _latestRecordingFrame = rawFrame;
        }
    }

    void SetCapture(CapturedImage capturedImage)
    {
        lock (_lockPreview)
        {
            // Apple's recommended pattern: Keep only the latest frame
            // Dispose the old preview immediately if we have a new one
            if (_preview != null && capturedImage != null)
            {
                _preview.Dispose();
                _preview = null;
            }

            // Dispose any queued frame
            _kill?.Dispose();
            _kill = _preview;
            _preview = capturedImage;
        }

        if (capturedImage != null)
        {
            FormsControl.OnAppleNativePreviewFrameBuffered();
        }
    }

    /// <summary>
    /// Takes the texture away from the paint thread. Always before the scaler that owns it frees it.
    /// </summary>
    private void ClearGpuPreview()
    {
        lock (_lockGpuPreview)
        {
            _gpuPreviewTexture = null;
            _gpuPreviewWidth = 0;
            _gpuPreviewHeight = 0;
        }
    }

    private void DisposeMetalScaler()
    {
        ClearGpuPreview();
        _metalScaler?.Dispose();
        _metalScaler = null;
    }

    /// <summary>
    /// GPU zero-copy preview: wraps cached Metal texture as SKImage on paint thread.
    /// Call from SkiaCamera.Paint() which has GRContext. Returns null if no texture ready.
    /// </summary>
    public SKImage GetPreviewImageGpu(GRContext grContext)
    {
        if (grContext == null)
            return null;

        // wrapped inside the lock: the image holds the texture itself from then on, before that a stop could free it
        lock (_lockGpuPreview)
        {
            var texture = _gpuPreviewTexture;
            var w = _gpuPreviewWidth;
            var h = _gpuPreviewHeight;

            if (texture == null || w <= 0 || h <= 0)
                return null;

            try
            {
                var mtlInfo = new GRMtlTextureInfo(texture.Handle);
                using var backendTexture = new GRBackendTexture(w, h, false, mtlInfo);
                return SKImage.FromTexture(grContext, backendTexture, GRSurfaceOrigin.TopLeft, SKColorType.Bgra8888);
            }
            catch
            {
                return null;
            }
        }
    }


    #region INotifyPropertyChanged

    public event PropertyChangedEventHandler PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string propertyName = "")
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    #endregion

    #region Orientation Handling

    /// <summary>
    /// This rotates the preview frame for providing a correctly-rotated preview.
    /// Handles bitmap orientation based on sensor rotation and optional horizontal flip.
    /// </summary>
    /// <param name="bitmap"></param>
    /// <param name="sensor"></param>
    /// <returns></returns>
    public SKBitmap HandleOrientationForPreview(SKBitmap bitmap, double sensor, bool flip)
    {
        SKBitmap rotated;
        switch (sensor)
        {
            case 180:
                rotated = new SKBitmap(bitmap.Width, bitmap.Height);
                using (var surface = new SKCanvas(rotated))
                {
                    surface.Translate(bitmap.Width / 2.0f, bitmap.Height / 2.0f);
                    surface.RotateDegrees(180);
                    if (flip)
                    {
                        surface.Scale(1, -1);
                    }
                    surface.Translate(-bitmap.Width / 2.0f, -bitmap.Height / 2.0f);
                    surface.DrawBitmap(bitmap, 0, 0);
                }
                return rotated;

            case 270:
                rotated = new SKBitmap(bitmap.Height, bitmap.Width);
                using (var surface = new SKCanvas(rotated))
                {
                    surface.Translate(0, rotated.Height);
                    surface.RotateDegrees(270);
                    if (flip)
                    {
                        surface.Scale(1, -1);
                        surface.Translate(0, -bitmap.Height);
                    }
                    surface.DrawBitmap(bitmap, 0, 0);
                }
                return rotated;

            case 90:
                rotated = new SKBitmap(bitmap.Height, bitmap.Width);
                using (var surface = new SKCanvas(rotated))
                {
                    surface.Translate(rotated.Width, 0);
                    surface.RotateDegrees(90);
                    if (flip)
                    {
                        surface.Scale(1, -1);
                        surface.Translate(0, -bitmap.Height);
                    }
                    surface.DrawBitmap(bitmap, 0, 0);
                }
                return rotated;

            default:
                if (flip)
                {
                    rotated = new SKBitmap(bitmap.Width, bitmap.Height);
                    using (var surface = new SKCanvas(rotated))
                    {
                        surface.Translate(0, bitmap.Height);
                        surface.Scale(1, -1);
                        surface.DrawBitmap(bitmap, 0, 0);
                    }
                    return rotated;
                }
                return bitmap;
        }
    }

    public void UpdateOrientationFromMainThread()
    {
        _uiOrientation = GetInterfaceOrientation();
        _deviceOrientation = UIDevice.CurrentDevice.Orientation;
        UpdateDetectOrientation();
    }

    /// <summary>
    /// The app's interface orientation, read from the foreground UIWindowScene (the first window
    /// scene when none is foreground active). iOS 27 answers Unknown from
    /// UIApplication.StatusBarOrientation in scene-based apps, which sent GetRotation to its
    /// default (0) and turned the preview sideways; the status bar is now the fallback only when
    /// no window scene answers. UIKit: call on the main thread only, callers off it use the
    /// cached <see cref="_uiOrientation"/>.
    /// </summary>
    static UIInterfaceOrientation GetInterfaceOrientation()
    {
        try
        {
            if (OperatingSystem.IsIOSVersionAtLeast(13) || OperatingSystem.IsMacCatalystVersionAtLeast(13))
            {
                UIWindowScene scene = null;
                foreach (var connected in UIApplication.SharedApplication.ConnectedScenes)
                {
                    if (connected is UIWindowScene windowScene)
                    {
                        if (windowScene.ActivationState == UISceneActivationState.ForegroundActive)
                        {
                            scene = windowScene;
                            break;
                        }
                        scene ??= windowScene;
                    }
                }

                if (scene != null)
                {
                    var orientation = OperatingSystem.IsIOSVersionAtLeast(16) || OperatingSystem.IsMacCatalystVersionAtLeast(16)
                        ? scene.EffectiveGeometry.InterfaceOrientation
                        : scene.InterfaceOrientation;

                    if (orientation != UIInterfaceOrientation.Unknown)
                        return orientation;
                }
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine($"[NativeCameraiOS] GetInterfaceOrientation: {e.Message}");
        }

        return UIApplication.SharedApplication.StatusBarOrientation;
    }

    public void UpdateDetectOrientation()
    {
        if (_videoDataOutput?.Connections?.Any() == true)
        {
            // Get current video orientation from connection
            var videoConnection = _videoDataOutput.ConnectionFromMediaType(AVMediaTypes.Video.GetConstant());
            if (videoConnection != null && videoConnection.SupportsVideoOrientation)
            {
                _videoOrientation = videoConnection.VideoOrientation;
            }

            CurrentRotation = GetRotation(
                _uiOrientation,
                _videoOrientation,
                _deviceInput?.Device?.Position ?? AVCaptureDevicePosition.Back);

        }
    }

    public Rotation GetRotation(
        UIInterfaceOrientation interfaceOrientation,
        AVCaptureVideoOrientation videoOrientation,
        AVCaptureDevicePosition cameraPosition)
    {
        /*
         Calculate the rotation between the videoOrientation and the interfaceOrientation.
         The direction of the rotation depends upon the camera position.
         */

        switch (videoOrientation)
        {
            case AVCaptureVideoOrientation.Portrait:
                switch (interfaceOrientation)
                {
                    case UIInterfaceOrientation.LandscapeRight:
                        if (cameraPosition == AVCaptureDevicePosition.Front)
                        {
                            return Rotation.rotate90Degrees;
                        }
                        else
                        {
                            return Rotation.rotate270Degrees;
                        }

                    case UIInterfaceOrientation.LandscapeLeft:
                        if (cameraPosition == AVCaptureDevicePosition.Front)
                        {
                            return Rotation.rotate270Degrees;
                        }
                        else
                        {
                            return Rotation.rotate90Degrees;
                        }

                    case UIInterfaceOrientation.Portrait:
                        return Rotation.rotate0Degrees;

                    case UIInterfaceOrientation.PortraitUpsideDown:
                        return Rotation.rotate180Degrees;

                    default:
                        return Rotation.rotate0Degrees;
                }

            case AVCaptureVideoOrientation.PortraitUpsideDown:
                switch (interfaceOrientation)
                {
                    case UIInterfaceOrientation.LandscapeRight:
                        if (cameraPosition == AVCaptureDevicePosition.Front)
                        {
                            return Rotation.rotate270Degrees;
                        }
                        else
                        {
                            return Rotation.rotate90Degrees;
                        }

                    case UIInterfaceOrientation.LandscapeLeft:
                        if (cameraPosition == AVCaptureDevicePosition.Front)
                        {
                            return Rotation.rotate90Degrees;
                        }
                        else
                        {
                            return Rotation.rotate270Degrees;
                        }

                    case UIInterfaceOrientation.Portrait:
                        return Rotation.rotate180Degrees;

                    case UIInterfaceOrientation.PortraitUpsideDown:
                        return Rotation.rotate0Degrees;

                    default:
                        return Rotation.rotate180Degrees;
                }

            case AVCaptureVideoOrientation.LandscapeRight:
                switch (interfaceOrientation)
                {
                    case UIInterfaceOrientation.LandscapeRight:
                        return Rotation.rotate0Degrees;

                    case UIInterfaceOrientation.LandscapeLeft:
                        return Rotation.rotate180Degrees;

                    case UIInterfaceOrientation.Portrait:
                        if (cameraPosition == AVCaptureDevicePosition.Front)
                        {
                            return Rotation.rotate270Degrees;
                        }
                        else
                        {
                            return Rotation.rotate90Degrees;
                        }

                    case UIInterfaceOrientation.PortraitUpsideDown:
                        if (cameraPosition == AVCaptureDevicePosition.Front)
                        {
                            return Rotation.rotate90Degrees;
                        }
                        else
                        {
                            return Rotation.rotate270Degrees;
                        }

                    default:
                        return Rotation.rotate0Degrees;
                }

            case AVCaptureVideoOrientation.LandscapeLeft:
                switch (interfaceOrientation)
                {
                    case UIInterfaceOrientation.LandscapeLeft:
                        return Rotation.rotate0Degrees;

                    case UIInterfaceOrientation.LandscapeRight:
                        return Rotation.rotate180Degrees;

                    case UIInterfaceOrientation.Portrait:
                        if (cameraPosition == AVCaptureDevicePosition.Front)
                        {
                            return Rotation.rotate90Degrees;
                        }
                        else
                        {
                            return Rotation.rotate270Degrees;
                        }

                    case UIInterfaceOrientation.PortraitUpsideDown:
                        if (cameraPosition == AVCaptureDevicePosition.Front)
                        {
                            return Rotation.rotate270Degrees;
                        }
                        else
                        {
                            return Rotation.rotate90Degrees;
                        }

                    default:
                        return Rotation.rotate0Degrees;
                }

            default:
                return Rotation.rotate0Degrees;
        }
    }

    #endregion

    #region VIDEO RECORDING

    /// <summary>
    /// Gets the currently selected video format based on user settings.
    /// Returns format from actual camera capabilities, matching Windows/Android pattern.
    /// </summary>
    /// <returns>Current video format or null if not available</returns>
    public VideoFormat GetCurrentVideoFormat()
    {
        try
        {
            // 1. Try to return actual active format if camera is running
            if (CaptureDevice?.ActiveFormat != null)
            {
                int activeFps = 30;
                if (CaptureDevice.ActiveVideoMinFrameDuration.Value > 0)
                {
                    activeFps = (int)(CaptureDevice.ActiveVideoMinFrameDuration.TimeScale / CaptureDevice.ActiveVideoMinFrameDuration.Value);
                }

                var desc = CaptureDevice.ActiveFormat.FormatDescription as CMVideoFormatDescription;
                if (desc != null)
                {
                    var dims = desc.Dimensions;
                    Debug.WriteLine($"[NativeCamera.Apple] GetCurrentVideoFormat: Returning ACTIVE format {dims.Width}x{dims.Height}@{activeFps}");
                    return new VideoFormat
                    {
                        Index = -1,
                        Width = dims.Width,
                        Height = dims.Height,
                        FrameRate = activeFps,
                        Codec = "H.264",
                        BitRate = 8_000_000, // Estimate or placeholder
                        FormatId = $"Active_{dims.Width}x{dims.Height}@{activeFps}"
                    };
                }
            }

            var quality = FormsControl.VideoQuality;

            // Manual mode: use VideoFormatIndex to select from predefined formats
            if (quality == VideoQuality.Manual)
            {
                var formats = GetPredefinedVideoFormats();
                var idx = FormsControl.VideoFormatIndex;
                if (idx >= 0 && idx < formats.Count)
                {
                    Debug.WriteLine($"[NativeCamera.Apple] GetCurrentVideoFormat: Manual mode, index {idx} -> {formats[idx].Width}x{formats[idx].Height}@{formats[idx].FrameRate}");
                    return formats[idx];
                }

                Debug.WriteLine($"[NativeCamera.Apple] GetCurrentVideoFormat: Manual mode but invalid index {idx}, using first format");
                return formats.FirstOrDefault() ?? new VideoFormat { Width = 1920, Height = 1080, FrameRate = 30, Codec = "H.264", BitRate = 8_000_000, FormatId = "1080p30" };
            }

            // Preset modes: find best match from actual available formats
            var availableFormats = GetPredefinedVideoFormats();

            var targetResolution = quality switch
            {
                VideoQuality.Low => (width: 640, height: 480),
                VideoQuality.Standard => (width: 1280, height: 720),
                VideoQuality.High => (width: 1920, height: 1080),
                VideoQuality.Ultra => (width: 3840, height: 2160),
                _ => (width: 1920, height: 1080)
            };

            // Determine target FPS
            int targetFps = 30;
            if (quality == VideoQuality.Ultra)
            {
                targetFps = 60;
            }

            var bestFormat = availableFormats
                .OrderBy(f => Math.Abs((f.Width * f.Height) - (targetResolution.width * targetResolution.height)))
                .ThenBy(f => Math.Abs(f.FrameRate - targetFps)) // Prefer closest FPS (60 vs 240 -> 60 wins)
                .ThenByDescending(f => f.FrameRate)
                .FirstOrDefault();

            if (bestFormat != null)
            {
                // Clamp reported FPS to target if the format supports higher
                // This reflects that we will limit the FPS in ConfigureSession
                var reportedFps = bestFormat.FrameRate;
                if (reportedFps > targetFps)
                {
                    reportedFps = targetFps;
                }

                Debug.WriteLine($"[NativeCamera.Apple] GetCurrentVideoFormat: {quality} quality -> {bestFormat.Width}x{bestFormat.Height}@{reportedFps} (Base: {bestFormat.FrameRate})");

                // Return a copy with adjusted FPS
                return new VideoFormat
                {
                    Index = -1,
                    Width = bestFormat.Width,
                    Height = bestFormat.Height,
                    FrameRate = reportedFps,
                    Codec = bestFormat.Codec,
                    BitRate = bestFormat.BitRate,
                    FormatId = bestFormat.FormatId
                };
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Error getting current video format: {ex.Message}");
        }

        // Final fallback
        Debug.WriteLine($"[NativeCamera.Apple] GetCurrentVideoFormat: Using fallback default 1080p30");
        return new VideoFormat { Width = 1920, Height = 1080, FrameRate = 30, Codec = "H.264", BitRate = 8_000_000, FormatId = "1080p30" };
    }

    /// <summary>
    /// Setup movie file output for video recording
    /// </summary>
    private async Task SetupMovieFileOutput()
    {
        if (_movieFileOutput != null)
            return; // Already set up

        _movieFileOutput = new AVCaptureMovieFileOutput();

        // Configure video settings based on current video quality
        ConfigureVideoSettings();

        // Configure AVAudioSession for video recording with AGC (system-level voice processing)
        // Track if audio setup succeeds - if not, we'll record video-only
        bool audioSessionReady = false;
        if (_recordAudio)
        {
            try
            {
                var audioSession = AVAudioSession.SharedInstance();
                NSError sessionError;

                audioSession.SetCategory(AVAudioSessionCategory.PlayAndRecord,
                    AVAudioSessionCategoryOptions.DefaultToSpeaker | AVAudioSessionCategoryOptions.AllowBluetooth,
                    out sessionError);
                if (sessionError != null)
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Audio session category error: {sessionError}");
                    // Category error is often recoverable, continue trying
                }

                var avMode = _audioMode switch
                {
                    CameraAudioMode.VideoRecording => AVAudioSession.ModeVideoRecording,
                    CameraAudioMode.Flat           => AVAudioSession.ModeMeasurement,
                    _                              => AVAudioSession.ModeDefault,
                };
                audioSession.SetMode(avMode, out sessionError);
                if (sessionError != null)
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Audio session mode error: {sessionError}");
                }
                else
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Audio session mode set to {_audioMode} ({avMode})");
                }

                // SetActive is the critical call - if mic is in use by phone call, this will fail
                audioSession.SetActive(true, out sessionError);
                if (sessionError != null)
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Audio session activation error: {sessionError}");
                    Debug.WriteLine("[NativeCamera.Apple] Microphone may be in use by another app (phone call?). Recording video without audio.");
                    _recordAudio = false;
                }
                else
                {
                    audioSessionReady = true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NativeCamera.Apple] AVAudioSession setup error: {ex.Message}");
                Debug.WriteLine("[NativeCamera.Apple] Cannot access microphone. Recording video without audio.");
                _recordAudio = false;
            }
        }

        _session.BeginConfiguration();

        // Add audio input if audio recording is enabled and session is ready
        if (_recordAudio && audioSessionReady)
        {
            bool audioInputAdded = await SetupAudioInputSafe();
            if (!audioInputAdded)
            {
                Debug.WriteLine("[NativeCamera.Apple] Failed to add audio input. Recording video without audio.");
                _recordAudio = false;
            }
        }

        // Add movie file output
        if (_session.CanAddOutput(_movieFileOutput))
        {
            _session.AddOutput(_movieFileOutput);
            Debug.WriteLine("[NativeCamera.Apple] Movie file output added to session");
        }
        else
        {
            _session.CommitConfiguration();
            throw new InvalidOperationException("Cannot add movie file output to capture session");
        }

        // CRITICAL: Ensure video data output connection remains enabled for preview
        // After adding movie file output, verify the video data output is still active
        var videoDataConnection = _videoDataOutput?.ConnectionFromMediaType(AVMediaTypes.Video.GetConstant());
        if (videoDataConnection != null)
        {
            videoDataConnection.Enabled = true;
            ApplyVideoStabilization(videoDataConnection, "preview");
            Debug.WriteLine($"[NativeCamera.Apple] Video data output connection enabled: {videoDataConnection.Enabled}, active: {videoDataConnection.Active}");
        }

        ApplyVideoStabilization(_movieFileOutput.ConnectionFromMediaType(AVMediaTypes.Video.GetConstant()), "movie");

        _session.CommitConfiguration();

        // Reset preview texture after session reconfiguration - IOSurface pool changes
        ResetPreviewTexture();
    }

    #region IAudioCapture Implementation

    public bool IsCapturing => _isAudioCapturing;
    private volatile bool _isAudioCapturing;
    public int SampleRate { get; private set; }
    public int Channels { get; private set; }
    public AudioBitDepth BitDepth { get; private set; } = AudioBitDepth.Pcm16Bit;

    // IAudioCapture.AudioMode backed by the same field used by INativeCamera.SetAudioMode
    CameraAudioMode IAudioCapture.AudioMode
    {
        get => _audioMode;
        set => _audioMode = value;
    }

    public event EventHandler<AudioSample> SampleAvailable;

    /// <summary>
    /// Get list of available audio input devices
    /// </summary>
    public Task<List<AudioDeviceInfo>> GetAvailableDevicesAsync()
    {
        var devices = new List<AudioDeviceInfo>();
        try
        {
            var audioSession = AVAudioSession.SharedInstance();
            var availableInputs = audioSession.AvailableInputs;

            if (availableInputs != null)
            {
                for (int i = 0; i < availableInputs.Length; i++)
                {
                    var input = availableInputs[i];
                    devices.Add(new AudioDeviceInfo
                    {
                        Index = i,
                        Id = input.UID,
                        Name = input.PortName,
                        IsDefault = audioSession.CurrentRoute?.Inputs?.Any(r => r.UID == input.UID) ?? false
                    });
                    Debug.WriteLine($"[NativeCamera.Apple] Available audio device [{i}]: {input.PortName} (UID: {input.UID})");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Error getting audio devices: {ex.Message}");
        }
        return Task.FromResult(devices);
    }

    public async Task<bool> StartAsync(int sampleRate = 44100, int channels = 1, AudioBitDepth bitDepth = AudioBitDepth.Pcm16Bit, int deviceIndex = -1)
    {
        if (_isAudioCapturing) return true;

        try
        {
            var authStatus = AVCaptureDevice.GetAuthorizationStatus(AVMediaTypes.Audio.GetConstant());
            if (authStatus != AVAuthorizationStatus.Authorized)
            {
                var allowed = await AVCaptureDevice.RequestAccessForMediaTypeAsync(AVMediaTypes.Audio.GetConstant());
                if (!allowed)
                {
                    Debug.WriteLine("[NativeCamera] Audio permission denied");
                    return false;
                }
            }

            // Select specific audio input device if requested, -1 keeps the system route
            var audioSession = AVAudioSession.SharedInstance();
            var availableInputs = deviceIndex >= 0 ? audioSession.AvailableInputs : null;
            if (availableInputs != null && deviceIndex < availableInputs.Length)
            {
                var selectedInput = availableInputs[deviceIndex];
                NSError sessionError;
                if (audioSession.SetPreferredInput(selectedInput, out sessionError))
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Selected audio device [{deviceIndex}]: {selectedInput.PortName}");
                }
                else
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Failed to select audio device: {sessionError?.LocalizedDescription}");
                }
            }

            _session.BeginConfiguration();
            await SetupAudioInput();
            _session.CommitConfiguration();

            SampleRate = sampleRate;
            Channels = channels;
            BitDepth = bitDepth;

            _isAudioCapturing = true;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera] StartAsync failed: {ex}");
            return false;
        }
    }

    public Task StopAsync()
    {
        _isAudioCapturing = false;
        return Task.CompletedTask;
    }

    #endregion

    /// <summary>
    /// Setup audio input for video recording (microphone device only).
    /// For native recording with AVCaptureMovieFileOutput, we only need the audio INPUT device.
    /// We do NOT add AVCaptureAudioDataOutput because it would consume audio samples
    /// before AVCaptureMovieFileOutput can capture them.
    /// </summary>
    private async Task SetupAudioInput()
    {
        await SetupAudioInputSafe();
    }

    /// <summary>
    /// Setup audio input for video recording with explicit success/failure return.
    /// Returns true if audio input was successfully added, false otherwise.
    /// This allows the caller to fall back to video-only recording if audio is unavailable.
    /// </summary>
    private async Task<bool> SetupAudioInputSafe()
    {
        try
        {
            // Setup Audio Input (microphone device)
            if (_audioInput == null)
            {
                var audioDevice = AVCaptureDevice.GetDefaultDevice(AVMediaTypes.Audio);
                if (audioDevice == null)
                {
                    Debug.WriteLine("[NativeCamera.Apple] No audio device available");
                    return false;
                }

                _audioInput = AVCaptureDeviceInput.FromDevice(audioDevice, out var error);
                if (_audioInput == null)
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Failed to create audio input: {error?.LocalizedDescription}");
                    return false;
                }

                if (!_session.CanAddInput(_audioInput))
                {
                    Debug.WriteLine("[NativeCamera.Apple] Cannot add audio input to session - microphone may be in use");
                    _audioInput?.Dispose();
                    _audioInput = null;
                    return false;
                }

                _session.AddInput(_audioInput);
                Debug.WriteLine("[NativeCamera.Apple] Audio input (microphone) added for native recording");
                return true;
            }

            // Audio input already exists
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Error setting up audio input: {ex.Message}");
            _audioInput?.Dispose();
            _audioInput = null;
            return false;
        }
    }

    /// <summary>
    /// Configure video recording settings based on current video quality
    /// </summary>
    private void ConfigureVideoSettings()
    {
        if (_movieFileOutput == null)
            return;

        var quality = FormsControl.VideoQuality;

        // Get video formats and settings
        var (preset, settings) = GetVideoPresetAndSettings(quality);

        // Apply video settings if available - let AVCaptureMovieFileOutput use defaults
        // The movie file output will automatically configure appropriate settings

        Debug.WriteLine($"[NativeCamera.Apple] Configured video settings for quality: {quality}");

        ResetPreviewTexture();
    }

    /// <summary>
    /// Get video preset and settings based on video quality.
    /// For presets: picks best available format from camera instead of hardcoded resolutions.
    /// </summary>
    private (NSString preset, NSDictionary settings) GetVideoPresetAndSettings(VideoQuality quality)
    {
        // Helper to pick the first supported preset
        NSString ChoosePreset(params NSString[] presets)
        {
            foreach (var p in presets)
            {
                try { if (_session != null && _session.CanSetSessionPreset(p)) return p; } catch { }
            }
            return AVCaptureSession.PresetHigh;
        }

        if (quality == VideoQuality.Manual)
        {
            return GetManualVideoSettings();
        }

        // For preset modes: find best match from actual available formats
        var availableFormats = GetPredefinedVideoFormats();

        // Target resolutions for each quality level
        var targetResolution = quality switch
        {
            VideoQuality.Low => (width: 640, height: 480),       // 480p
            VideoQuality.Standard => (width: 1280, height: 720),  // 720p
            VideoQuality.High => (width: 1920, height: 1080),     // 1080p
            VideoQuality.Ultra => (width: 3840, height: 2160),    // 4K
            _ => (width: 1920, height: 1080)
        };

        // Find closest match from available formats
        var bestFormat = availableFormats
            .OrderBy(f => Math.Abs((f.Width * f.Height) - (targetResolution.width * targetResolution.height)))
            .ThenBy(f => Math.Abs(f.FrameRate - 30)) // Prioritize 30fps
            .FirstOrDefault();

        if (bestFormat != null)
        {
            var settings = CreateVideoSettings(bestFormat.Width, bestFormat.Height, (int)bestFormat.FrameRate);

            // Pick appropriate preset based on actual resolution
            NSString preset = (bestFormat.Width, bestFormat.Height) switch
            {
                (3840, 2160) => ChoosePreset(AVCaptureSession.Preset3840x2160, AVCaptureSession.PresetHigh),
                (1920, 1080) => ChoosePreset(AVCaptureSession.Preset1920x1080, AVCaptureSession.PresetHigh),
                (1280, 720) => ChoosePreset(AVCaptureSession.Preset1280x720, AVCaptureSession.PresetHigh),
                (640, 480) => ChoosePreset(AVCaptureSession.Preset640x480, AVCaptureSession.PresetHigh),
                _ => AVCaptureSession.PresetHigh
            };

            Debug.WriteLine($"[NativeCamera.Apple] {quality} quality -> matched to {bestFormat.Width}x{bestFormat.Height}@{bestFormat.FrameRate}fps");
            return (preset, settings);
        }

        // Fallback to hardcoded presets if no formats available
        Debug.WriteLine($"[NativeCamera.Apple] {quality} quality -> using fallback preset");
        return quality switch
        {
            VideoQuality.Low => (ChoosePreset(AVCaptureSession.Preset640x480, AVCaptureSession.PresetHigh), CreateVideoSettings(640, 480, 30)),
            VideoQuality.Standard => (ChoosePreset(AVCaptureSession.Preset1280x720, AVCaptureSession.PresetHigh), CreateVideoSettings(1280, 720, 30)),
            VideoQuality.High => (ChoosePreset(AVCaptureSession.Preset1920x1080, AVCaptureSession.PresetHigh), CreateVideoSettings(1920, 1080, 30)),
            VideoQuality.Ultra => (ChoosePreset(AVCaptureSession.Preset3840x2160, AVCaptureSession.PresetHigh), CreateVideoSettings(3840, 2160, 30)),
            _ => (ChoosePreset(AVCaptureSession.Preset1920x1080, AVCaptureSession.PresetHigh), CreateVideoSettings(1920, 1080, 30))
        };
    }

    /// <summary>
    /// Create video settings dictionary
    /// </summary>
    private NSDictionary CreateVideoSettings(int width, int height, int frameRate)
    {
        var compressionProperties = NSDictionary.FromObjectsAndKeys(
            new NSObject[] { NSNumber.FromInt32(frameRate * 1000000) }, // Bitrate estimation
            new NSObject[] { AVVideo.AverageBitRateKey }
        );

        return NSDictionary.FromObjectsAndKeys(
            new NSObject[]
            {
                NSNumber.FromInt32(width),
                NSNumber.FromInt32(height),
                new NSString("avc1"),
                compressionProperties
            },
            new NSObject[]
            {
                AVVideo.WidthKey,
                AVVideo.HeightKey,
                AVVideo.CodecKey,
                AVVideo.CompressionPropertiesKey
            }
        );
    }

    /// <summary>
    /// Get manual video settings based on VideoFormatIndex
    /// </summary>
    private (NSString preset, NSDictionary settings) GetManualVideoSettings()
    {
        var formats = GetPredefinedVideoFormats();

        if (formats.Count > FormsControl.VideoFormatIndex)
        {
            var selectedFormat = formats[FormsControl.VideoFormatIndex];
            var settings = CreateVideoSettings(
                selectedFormat.Width,
                selectedFormat.Height,
                (int)selectedFormat.FrameRate);
            return (AVCaptureSession.PresetHigh, settings);
        }

        // Fallback to standard quality
        return (AVCaptureSession.PresetHigh, CreateVideoSettings(1920, 1080, 30));
    }

    /// <summary>
    /// Get video formats from ACTUAL camera device capabilities, not hardcoded values.
    /// Queries AVCaptureDevice.Formats to return what the hardware actually supports.
    /// </summary>
    public List<VideoFormat> GetPredefinedVideoFormats()
    {
        var formats = new List<VideoFormat>();

        try
        {
            var device = CaptureDevice;
            if (device?.Formats != null)
            {
                // Extract unique video resolutions from actual device formats
                var uniqueFormats = device.Formats
                    .Where(f => f.FormatDescription is CMVideoFormatDescription)
                    .Select(f =>
                    {
                        var desc = f.FormatDescription as CMVideoFormatDescription;
                        var dims = desc.Dimensions;

                        // Get max frame rate for this format
                        var maxFrameRate = 30; // Default
                        if (f.VideoSupportedFrameRateRanges?.Length > 0)
                        {
                            maxFrameRate = (int)Math.Round(f.VideoSupportedFrameRateRanges
                                .Max(r => r.MaxFrameRate));
                        }

                        return new
                        {
                            Width = (int)dims.Width,
                            Height = (int)dims.Height,
                            FPS = maxFrameRate,
                            Pixels = dims.Width * dims.Height
                        };
                    })
                    .GroupBy(f => new { f.Width, f.Height, f.FPS })
                    .Select(g => g.First())
                    .OrderByDescending(f => f.Pixels)
                    .ThenByDescending(f => f.FPS)
                    .ToList();

                var i = 0;
                foreach (var fmt in uniqueFormats)
                {
                    // Estimate bitrate based on resolution and framerate
                    int EstimateBitrate(int width, int height, int fps)
                    {
                        var pixelsPerSec = (long)width * height * fps;
                        var bps = (long)(pixelsPerSec * 0.07); // ~0.07 bits per pixel
                        if (bps < 2_000_000) bps = 2_000_000;   // Min 2 Mbps
                        if (bps > 35_000_000) bps = 35_000_000; // Max 35 Mbps
                        return (int)bps;
                    }

                    formats.Add(new VideoFormat
                    {
                        Index = i++,
                        Width = fmt.Width,
                        Height = fmt.Height,
                        FrameRate = fmt.FPS,
                        Codec = "H.264",
                        BitRate = EstimateBitrate(fmt.Width, fmt.Height, fmt.FPS),
                        FormatId = $"{fmt.Width}x{fmt.Height}@{fmt.FPS}"
                    });
                }

                Debug.WriteLine($"[NativeCamera.Apple] GetPredefinedVideoFormats: Found {formats.Count} actual formats from camera");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] GetPredefinedVideoFormats error: {ex.Message}");
        }

        // Fallback if no formats found: return safe defaults
        if (formats.Count == 0)
        {
            Debug.WriteLine("[NativeCamera.Apple] GetPredefinedVideoFormats: No camera formats available, using fallback defaults");
            formats.AddRange(new[]
            {
                new VideoFormat { Width = 1920, Height = 1080, FrameRate = 30, Codec = "H.264", BitRate = 8_000_000, FormatId = "1080p30" },
                new VideoFormat { Width = 1280, Height = 720, FrameRate = 30, Codec = "H.264", BitRate = 5_000_000, FormatId = "720p30" },
                new VideoFormat { Width = 640, Height = 480, FrameRate = 30, Codec = "H.264", BitRate = 2_000_000, FormatId = "480p30" }
            });
        }

        return formats;
    }

    /// <summary>
    /// Clean up movie file output resources
    /// </summary>
    private void CleanupMovieFileOutput()
    {
        try
        {
            if (_session != null)
            {
                _session.BeginConfiguration();

                if (_movieFileOutput != null)
                {
                    _session.RemoveOutput(_movieFileOutput);
                }

                // Clean up audio input if it exists
                if (_audioInput != null)
                {
                    _session.RemoveInput(_audioInput);
                    _audioInput?.Dispose();
                    _audioInput = null;
                    Debug.WriteLine("[NativeCamera.Apple] Audio input removed and disposed");
                }

                _session.CommitConfiguration();

                // Reset preview texture after session reconfiguration - IOSurface pool changes
                ResetPreviewTexture();
            }

            _movieFileOutput?.Dispose();
            _movieFileOutput = null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Error cleaning up movie file output: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts video recording
    /// </summary>
    public async Task StartVideoRecording()
    {
        if (_isRecordingVideo || _session == null)
            return;

        try
        {
            Debug.WriteLine("[NativeCamera.Apple] Starting video recording...");

            // We use PresetInputPriority with manual format/FPS configuration,
            // so we must NOT switch to a specific session preset here — doing so
            // would override ActiveFormat and ActiveVideoMin/MaxFrameDuration,
            // locking the camera to a fixed FPS and breaking low-light exposure.

            // Setup movie file output if not already created
            await SetupMovieFileOutput();

            // Create temporary file URL for video recording
            var fileName = $"video_{DateTime.Now:yyyyMMdd_HHmmss}.mov";
            var documentsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var videoPath = Path.Combine(documentsPath, fileName);
            _currentVideoUrl = NSUrl.FromFilename(videoPath);

            // Set video orientation on the capture connection to ensure correct playback orientation
            var videoConnection = _movieFileOutput.ConnectionFromMediaType(AVMediaTypes.Video.GetConstant());
            if (videoConnection != null && videoConnection.SupportsVideoOrientation)
            {
                // Map device rotation to AVCaptureVideoOrientation
                var orientation = DeviceRotationToVideoOrientation(FormsControl.DeviceRotation);
                videoConnection.VideoOrientation = orientation;
                Debug.WriteLine($"[NativeCamera.Apple] Set video orientation to: {orientation} (DeviceRotation: {FormsControl.DeviceRotation})");
            }

            // Same rule as the selfie still: the file is mirrored only when the app keeps the
            // mirrored preview look (MirrorSavedSelfiePhoto=false). The output connection is
            // unmirrored by default, so with the default preview (mirrored) the clip did not
            // match the screen.
            if (videoConnection != null && videoConnection.SupportsVideoMirroring)
            {
                var mirrorClip = !FormsControl.MirrorSavedSelfiePhoto &&
                                 (FormsControl.CameraDevice?.Position ?? FormsControl.Facing) == CameraPosition.Selfie;
                videoConnection.AutomaticallyAdjustsVideoMirroring = false;
                videoConnection.VideoMirrored = mirrorClip;
            }

            ApplyVideoStabilization(videoConnection, "movie");

            // Start recording
            _movieFileOutput.StartRecordingToOutputFile(_currentVideoUrl, this);

            _isRecordingVideo = true;
            _recordingStartTime = DateTime.Now;

            // Start progress timer (fire every second)
            _progressTimer = NSTimer.CreateRepeatingScheduledTimer(1.0, timer =>
            {
                if (_isRecordingVideo)
                {
                    var elapsed = DateTime.Now - _recordingStartTime;
                    RecordingProgress?.Invoke(elapsed);
                }
            });

            Debug.WriteLine("[NativeCamera.Apple] Video recording started successfully");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Failed to start video recording: {ex.Message}");
            _isRecordingVideo = false;
            CleanupMovieFileOutput();
            RecordingFailed?.Invoke(ex);
        }
    }

    /// <summary>
    /// Converts device rotation (degrees) to AVCaptureVideoOrientation for native recording.
    /// Selfie camera sensor is mirrored, so landscape orientations are swapped.
    /// </summary>
    private AVCaptureVideoOrientation DeviceRotationToVideoOrientation(int deviceRotation)
    {
        var normalizedRotation = deviceRotation % 360;
        if (normalizedRotation < 0)
            normalizedRotation += 360;

        var isSelfie = FormsControl?.Facing == CameraPosition.Selfie;

        return normalizedRotation switch
        {
            0 => AVCaptureVideoOrientation.Portrait,
            90 => isSelfie ? AVCaptureVideoOrientation.LandscapeRight : AVCaptureVideoOrientation.LandscapeLeft,
            180 => AVCaptureVideoOrientation.PortraitUpsideDown,
            270 => isSelfie ? AVCaptureVideoOrientation.LandscapeLeft : AVCaptureVideoOrientation.LandscapeRight,
            _ => AVCaptureVideoOrientation.Portrait
        };
    }

    /// <summary>
    /// Stops video recording
    /// </summary>
    public async Task StopVideoRecording()
    {
        if (!_isRecordingVideo || _movieFileOutput == null)
            return;

        try
        {
            Debug.WriteLine("[NativeCamera.Apple] Stopping video recording...");

            // Stop progress timer
            _progressTimer?.Invalidate();
            _progressTimer = null;

            // Stop recording (this will trigger FinishedRecording delegate method)
            _movieFileOutput.StopRecording();

            Debug.WriteLine("[NativeCamera.Apple] Video recording stop initiated");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Failed to stop video recording: {ex.Message}");
            _isRecordingVideo = false;
            CleanupMovieFileOutput();
            RecordingFailed?.Invoke(ex);
        }
    }

    /// <summary>
    /// Gets whether video recording is supported on this camera
    /// </summary>
    /// <returns>True if video recording is supported</returns>
    public bool CanRecordVideo()
    {
        try
        {
            // Check if we have a session and device that supports video recording
            return _session != null &&
                   _deviceInput?.Device != null &&
                   _deviceInput.Device.HasMediaType(AVMediaTypes.Video);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Set whether to record audio with video
    /// </summary>
    /// <param name="recordAudio">True to record audio, false for silent video</param>
    public void SetRecordAudio(bool recordAudio)
    {
        _recordAudio = recordAudio;
        System.Diagnostics.Debug.WriteLine($"[NativeCamera.Apple] SetRecordAudio: {recordAudio}");
    }

    private CameraAudioMode _audioMode = CameraAudioMode.Default;

    /// <summary>
    /// Set the audio session mode used during video recording
    /// </summary>
    public void SetAudioMode(CameraAudioMode mode)
    {
        _audioMode = mode;
        System.Diagnostics.Debug.WriteLine($"[NativeCamera.Apple] SetAudioMode: {mode}");
    }

    /// <summary>
    /// Save video to gallery
    /// </summary>
    /// <param name="videoFilePath">Path to video file</param>
    /// <param name="album">Optional album name</param>
    /// <returns>Gallery path if successful, null if failed</returns>
    public async Task<string> SaveVideoToGallery(string videoFilePath, string album, Metadata meta = null)
    {
        try
        {
            if (string.IsNullOrEmpty(videoFilePath) || !System.IO.File.Exists(videoFilePath))
            {
                Debug.WriteLine($"[NativeCamera.Apple] Video file not found: {videoFilePath}");
                return null;
            }

            // Re-export through AVAssetExportSession to inject Apple QuickTime metadata
            string reExportedPath = null;
            string fileToSave = videoFilePath;
            if (meta != null)
            {
                reExportedPath = await SkiaCamera.ReExportWithAppleMetadataAsync(videoFilePath, meta);
                if (reExportedPath != null)
                    fileToSave = reExportedPath;
            }

            var videoUrl = NSUrl.FromFilename(fileToSave);
            var tcs = new TaskCompletionSource<string>();

            // Request photo library access
            var authorizationStatus = await PHPhotoLibrary.RequestAuthorizationAsync(PHAccessLevel.ReadWrite);
            if (authorizationStatus != PHAuthorizationStatus.Authorized && authorizationStatus != PHAuthorizationStatus.Limited)
            {
                Debug.WriteLine($"[NativeCamera.Apple] Photo library access denied. Status: {authorizationStatus}");
                if (reExportedPath != null) try { System.IO.File.Delete(reExportedPath); } catch { }
                return null;
            }

            // Use PHAssetCreationRequest + AddResource to preserve file-level metadata
            // (moov > meta box with camera info). PHAssetChangeRequest.FromVideo() re-muxes
            // the container and strips custom metadata.
            PHPhotoLibrary.SharedPhotoLibrary.PerformChanges(() =>
            {
                var request = PHAssetCreationRequest.CreationRequestForAsset();
                var resourceOptions = new PHAssetResourceCreationOptions
                {
                    OriginalFilename = System.IO.Path.GetFileName(videoFilePath)
                };
                request.AddResource(PHAssetResourceType.Video, videoUrl, resourceOptions);

                // Set GPS location on the Photos asset (iOS ignores ©xyz from file during import)
                if (meta != null && meta.GpsLatitude.HasValue && meta.GpsLongitude.HasValue)
                {
                    request.Location = new CLLocation(meta.GpsLatitude.Value, meta.GpsLongitude.Value);
                }

                // Set album if specified
                if (!string.IsNullOrEmpty(album))
                {
                    // Find or create album and add asset to it
                    var albumCollection = FindOrCreateAlbum(album);
                    if (albumCollection != null)
                    {
                        var albumChangeRequest = PHAssetCollectionChangeRequest.ChangeRequest(albumCollection);
                        albumChangeRequest?.AddAssets(new PHObject[] { request.PlaceholderForCreatedAsset });
                    }
                }
            },
            (success, error) =>
            {
                if (success)
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Video saved to gallery successfully");
                    tcs.SetResult(videoFilePath);
                }
                else
                {
                    Debug.WriteLine($"[NativeCamera.Apple] Failed to save video: {error?.LocalizedDescription}");
                    tcs.SetResult(null);
                }
            });

            var result = await tcs.Task;

            // Clean up re-exported temp file
            if (reExportedPath != null)
            {
                try { System.IO.File.Delete(reExportedPath); } catch { }
            }

            return result;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Error saving video to gallery: {ex.Message}");
            return null;
        }
    }


    /// <summary>
    /// Event fired when video recording completes successfully
    /// </summary>
    public Action<CapturedVideo> RecordingSuccess { get; set; }

    /// <summary>
    /// Event fired when video recording fails
    /// </summary>
    public Action<Exception> RecordingFailed { get; set; }

    /// <summary>
    /// Event fired when video recording progress updates
    /// </summary>
    public Action<TimeSpan> RecordingProgress { get; set; }

    /// <summary>
    /// Gets or sets whether pre-recording is enabled.
    /// </summary>
    public bool EnablePreRecording { get; set; }

    /// <summary>
    /// Gets or sets the duration of the pre-recording buffer.
    /// </summary>
    public TimeSpan PreRecordDuration { get; set; }

    #endregion

    #region IAVCaptureFileOutputRecordingDelegate Implementation

    /// <summary>
    /// Called when video recording finishes successfully or with an error
    /// </summary>
    [Export("captureOutput:didFinishRecordingToOutputFileAtURL:fromConnections:error:")]
    public void FinishedRecording(AVCaptureFileOutput captureOutput, NSUrl outputFileUrl, AVCaptureConnection[] connections, NSError error)
    {
        var recordingEndTime = DateTime.Now;
        var duration = recordingEndTime - _recordingStartTime;

        _isRecordingVideo = false;

        if (error != null)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Video recording failed: {error.LocalizedDescription}");
            CleanupMovieFileOutput();
            RecordingFailed?.Invoke(new Exception(error.LocalizedDescription));
            return;
        }

        try
        {
            // Get file info
            var filePath = outputFileUrl.Path;
            var fileAttributes = NSFileManager.DefaultManager.GetAttributes(filePath, out var fileError);
            var fileSizeBytes = fileError == null ? (long)fileAttributes.Size : 0;

            Debug.WriteLine($"[NativeCamera.Apple] Video recording completed. Duration: {duration:mm\\:ss}, Size: {fileSizeBytes / (1024 * 1024):F1} MB");

            // Create captured video object
            var capturedVideo = new CapturedVideo
            {
                FilePath = filePath,
                Duration = duration,
                Format = GetCurrentVideoFormat(),
                Facing = FormsControl.CameraDevice?.Position ?? FormsControl.Facing,
                Time = _recordingStartTime,
                FileSizeBytes = fileSizeBytes
            };

            // Fire success event on main thread
            NSOperationQueue.MainQueue.AddOperation(() =>
            {
                RecordingSuccess?.Invoke(capturedVideo);
            });

            Debug.WriteLine("[NativeCamera.Apple] Video recording completed successfully");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NativeCamera.Apple] Error processing recorded video: {ex.Message}");
            RecordingFailed?.Invoke(ex);
        }
        finally
        {
            CleanupMovieFileOutput();
        }
    }

    /// <summary>
    /// Called when video recording starts
    /// </summary>
    [Export("captureOutput:didStartRecordingToOutputFileAtURL:fromConnections:")]
    public void StartedRecording(AVCaptureFileOutput captureOutput, NSUrl outputFileUrl, AVCaptureConnection[] connections)
    {
        Debug.WriteLine("[NativeCamera.Apple] Video recording started successfully");
    }

    #endregion

}
#endif
