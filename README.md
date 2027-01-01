# SkiaCamera

Camera control, rendered with SkiaSharp and DrawnUI for .NET MAUI enabling real-time video processing, photo capture with metadata, and audio recording, AI/ML capture-friendly.
Use as Camera or a standalone Audio recorder inside any MAUI app by wrapping with a `Canvas`.  

## Features

- Cross-platform (Android, iOS, MacCatalyst, Windows) with hardware-accelerated SkiaSharp rendering
- Separate additional package for pure .NET harness
- Real-time preview effects (Sepia, B&W, Pastel) and custom SKSL shaders
- Photo capture with post-processing and metadata
- Video recording with real-time frame processing — overlays/effects baked in without post-processing
- Audio-only recording mode with real-time sample visualization
- [Pre-recording buffer](https://github.com/taublast/DrawnUi.Camera/blob/main/PreRecording.md) — capture seconds before the live recording started
- Abort recording without saving
- Manual and automatic camera selection with enumeration
- Capture format management with quality presets and manual format selection
- Zoom control with configurable limits
- Dual-channel flash control (preview torch + capture flash)
- GPS injection and custom EXIF for both photos and videos
- QR code and barcode detection in the live preview, passkey sign-in codes handed to the system (iOS)
- Built-in permission handling

**.NET 9 apps:** use the 1.10.9.14 camera packages, the last ones with .NET 9 targets. Version 1.11 and later target .NET 10 and .NET 11.

Read the [blog article](https://taublast.github.io/posts/VideoRecording) about the sample app coming along with this repo.

---


![vlc_0Y0bMKzuHM](https://github.com/user-attachments/assets/21ced7c4-7a05-44bc-ad39-9cfb44c3a4b4)

## What's New  1.11.0.1

 * .NET 11: `DrawnUi.Maui.Camera` targets net11.0 for Android, iOS, Mac Catalyst and Windows, and `DrawnUi.Net.Camera` targets net11.0, next to .NET 10.
 * Built on DrawnUi 1.11.0.15. The packages target .NET 10 and .NET 11; .NET 9 apps keep the 1.10.9.15 camera packages.
 * iPhone and Mac: a clip begins when you press the button, with sound and picture together from the first frame.
 * iPhone and Mac: clips open with a correctly exposed picture, also right after switching between photo and video or between front and back camera.
 * `StartVideoRecording()` called right after a settings change (`CaptureMode`, `Facing`, a format) starts the clip as soon as the camera is back with the new settings. `IsRecording` turns true at that moment.
 * `TakePicture()` called right after a settings change takes the photo as soon as the camera is back with the new settings.
 * `PauseVideoRecording()` and `ResumeVideoRecording()` work from the first moment, also while a recording is still starting.
 * `TakePicture()` works as soon as `State` is `On`, on iPhone, Mac and Android. On iPhone the photo is correctly exposed, also right after switching to the front camera.
 * iPhone and Mac: stable camera and mode switches while preview is on screen.
 * iPhone and Mac: memory stays level when you take many photos in a row.
 * Android: new `PrepareRecordingShaders()` builds your recording shader ahead. Call it when the user picks a look, and the first clip with it runs smoothly from its first frame.
 * Android: press the shutter again right after a photo: the next photo is taken as soon as the preview is back.
 * Android: every photo carries its own ISO, exposure time, aperture and focal length.
 * Android: the preview keeps running through long series of clips, also when the app holds on to preview pictures.
 * Android: `TryGetRgba` reads small pictures for AI models safely while a recording starts.
 * Windows: recordings stop quickly, also on a busy PC, and sound stays in time clip after clip.

## Previously 

 * Android: videos record correctly with every audio preset.
 * Android emulator: video recording works.
 * Android: video starts recording right when you press the button.
 * Android: filters show on the preview from first moment of recording.
 * Android: recording starts and stops instantly.
 * Android: smooth 25 fps video while recording.
 * Android: sound and picture in sync from first second.
 * The preview comes up live right after the first-launch permission prompts, also when the app asks for the permissions itself before turning the camera on. The camera never starts while the app is in the background. After updating, check your app's first launch: delays or extra `IsOn` calls added around the permission prompts are no longer needed.
 * Fixed a crash when the camera preview starts on iPhone and iPad.
 * Mac: the camera preview is live from the first frame.
 * Fixed camera orientation on iOS 27: preview, photos and videos come out upright.
 * Built on DrawnUi 1.10.9.1, the version follows DrawnUi's. Camera apps get with it:
   * crash and memory leak fixes;
   * much lower memory for pictures: images that show the same file share one decoded copy, and the image cache stays within `SkiaImageManager.CacheBudgetMb` (128 MB by default). Code that disposes or edits bitmaps it gets from `SkiaImageManager` sets `SkiaImageManager.ReuseBitmaps = false`;
   * forms that follow the on-screen keyboard: `AdaptToKeyboardAuto = true` on a `SkiaScroll`;
   * a long press opens the app's context menu on phones and tablets too, after 0.75 s by default;
   * Mac Catalyst: frames follow the screen's refresh, with less CPU spent between frames.
 * Android pre-recording: every new buffer starts empty, and keyframes are found in the encoder's own stream format, so the clip always opens on a keyframe.
 * Pictures with EXIF orientation 5 or 7 (rotated and mirrored) turn the right way in `CapturedImage`.
 * A capture or video format without a size yet describes its aspect ratio as `0:0`.
 * `DrawnUi.Net.Camera` is built on DrawnUi.Net 1.10.9.1.
 * iOS: the camera and a recording start without holding up the UI: the session, the audio engine and the video writer start on worker threads.
 * iOS: the camera restarts by itself when the system resets its media services, and the preview goes on.
 * iOS: the preview keeps running when a photo is taken right as the camera switches between photo and video.
 * iOS: `RenderFrameForRecording` gets the camera frame upright on a plain canvas, as on Android and in the preview, so a recording shader places its effects where the preview shows them.
 * A paused recording reports its real length in `CapturedVideo.Duration`, without the paused time.
 * iOS: recorded audio goes to the encoder with correct sample sizes.
 * iOS: a recording keeps going when you open Control Center.
 * Recordings with live processing (`UseRealtimeVideoProcessing`) report the clip's size and frame rate in `CapturedVideo.Format`, as the file plays, on iOS, Android and Windows.
 * Android: the preview reaches the screen straight from the GPU, without copying each frame through memory, on both the Vulkan and the OpenGL canvas: smooth in photo and video mode, at a fraction of the CPU time. Devices that can't share GPU buffers keep the previous preview path.
 * Android: an approximate location grant counts as allowed. Photos and clips get the location the system gives at that accuracy, and the user is not asked again for precise location.
 * Android: the library requires Android 7.0 (API 24) or newer, the minimum Google Play's automatic app protection accepts.
 * Android: photos and the fallback preview are converted from the camera's YUV frames by a GPU shader. The package no longer uses RenderScript, and it is built on DrawnUi 1.10.8.3, which no longer brings `AppoMobi.Maui.Native.Android`.

## Extending SkiaCamera

Subclass `SkiaCamera` to hook into lifecycle and GPU events:

```csharp
public class MyCamera : SkiaCamera
{
    /// <summary>
    /// Called when camera hardware state changes (Off → On, On → Off, etc.).
    /// Override to react to camera start/stop without subscribing to StateChanged event.
    /// </summary>
    public override void OnStateChanged(HardwareState state)
    {
        base.OnStateChanged(state);
        if (state == HardwareState.On)
        {
            // camera is ready
        }
    }
}
```

For custom native camera implementations that hold GPU-backed resources, implement `INativeCamera.InvalidateGpuResources()`:

```csharp
// Called automatically by SkiaCamera.Paint() when GRContext handle changes
// (e.g. app returns from background and Metal/GL context is recreated).
// Reset any GPU textures, surfaces, or pipelines so they are recreated fresh.
public void InvalidateGpuResources()
{
    // dispose stale GPU resources here
}
```

The default implementation is a no-op — only override when your native camera holds resources bound to the SkiaSharp GRContext.
## Sample Apps

- [SkiaCamera Demo](https://github.com/taublast/DrawnUi.Maui.Camera/tree/main/src/MAUI/Sample) - This repo: recording with processing, shaders, AI captions.
- [Filters Camera](https://github.com/taublast/ShadersCamera) - Still photo-camera with realtime SKSL shaders as photo-filters.
- [SolTempo](https://github.com/taublast/SolTempo) - Audio visualizer and BPM detector using SkiaCamera's audio monitoring capabilities.

## Installation

```bash
dotnet add package DrawnUi.Maui.Camera
```

Initialize DrawnUi inside `MauiProgram.cs`:

```csharp
builder.UseDrawnUi();
```

[Read more about DrawnUi initialization](https://taublast.github.io/DrawnUi/articles/getting-started.html).

## Quick Start

### XAML

```xml
xmlns:draw="http://schemas.appomobi.com/drawnUi/2023/draw"
xmlns:camera="clr-namespace:DrawnUi.Camera;assembly=DrawnUi.Maui.Camera"
```

```xml
<draw:Canvas
    HorizontalOptions="Fill"
    VerticalOptions="Fill"
    Gestures="Lock"
    RenderingMode="Accelerated">

    <camera:SkiaCamera
        x:Name="CameraControl"
        BackgroundColor="Black"
        PhotoQuality="Medium"
        Facing="Default"
        HorizontalOptions="Fill"
        VerticalOptions="Fill"
        ZoomLimitMax="10"
        ZoomLimitMin="1" />

</draw:Canvas>
```

### Code-Behind

```csharp
var camera = new SkiaCamera
{
    BackgroundColor = Colors.Black,
    PhotoQuality = CaptureQuality.Medium,
    Facing = CameraPosition.Default,
    HorizontalOptions = LayoutOptions.Fill,
    VerticalOptions = LayoutOptions.Fill,
    ZoomLimitMax = 10,
    ZoomLimitMin = 1
};

camera.IsOn = true;
```

> **Startup tip:** Set `IsOn = true` after the Canvas has drawn its first frame to avoid initialization race conditions:
> ```csharp
> Canvas.WillFirstTimeDraw += (sender, context) => {
>     Tasks.StartDelayed(TimeSpan.FromMilliseconds(500), () => {
>         CameraControl.IsOn = true;
>     });
> };
> ```

## ML/AI Frame Access

Use raw-frame hook when model needs clean camera input:

```csharp
public class MyCamera : SkiaCamera
{
    private readonly byte[] _rgba = new byte[224 * 224 * 4];
    private const float CropRatio = 1f;

    protected override void OnRawFrameAvailable(RawCameraFrame frame)
    {
        if (!frame.TryGetRgba(224, 224, _rgba, OutputOrientation.Portrait, CropRatio))
            return;

        // queue inference with _rgba
    }
}
```

`width` and `height` are always the final output dimensions after orientation and scaling. Helpers preserve aspect ratio automatically and center-crop when needed. `cropRatio` zooms further into that centered crop window: `1f` keeps the full crop window, `0.5f` keeps its centered half.

On Apple and Android GPU paths, crop + final rotation + scale are completed before the final `byte[]` readback.

Use `NewPreviewSet` only when you want to inspect the final displayed preview. It fires after preview display and may already include preview effects, shaders, and during recording the `ProcessFrame` overlay when `UseRecordingFramesForPreview = true`.

Rule of thumb:
- `OnRawFrameAvailable(RawCameraFrame frame)` + `frame.TryGetRgba(...)`: clean camera input for AI/ML.
- `OutputOrientation.Display`: match what the user sees.
- `OutputOrientation.Portrait`: portrait-up output for models that expect canonical upright frames.
- `cropRatio < 1f`: zoom into the center before scaling when the subject occupies only a small part of the frame.
- `frame.TryGetRgbaBytes(...)`: owned raw `RGBA8888` payload for custom backends.
- `frame.TryGetJpeg(...)` / `frame.TryGetPng(...)`: standard image payloads for hosted multimodal APIs.
- `NewPreviewSet`: analyze exactly what the user currently sees.

`RawCameraFrame.RawImage` is optional advanced access and may be null on zero-copy GPU paths. `RawImageRotation` tells how much raw-image consumers still need to rotate to reach display orientation. `DisplayRotation` tells how the current preview is rotated relative to portrait. Prefer `frame.TryGetRgba(...)` for portable ML code, `frame.TryGetRgbaBytes(...)` for raw custom uploads, and `frame.TryGetJpeg(...)` / `frame.TryGetPng(...)` when the destination expects a normal image file payload.

## Orientation Handling

Lock the app to portrait at the platform level for correct saved video orientation. UI controls can still respond to device tilt by rotating individually.

**Android** (`Platforms/Android/MainActivity.cs`):
```csharp
[Activity(ScreenOrientation = ScreenOrientation.SensorPortrait, ...)]
```

**iOS** (`Platforms/iOS/Info.plist`):
```xml
<key>UIRequiresFullScreen</key>
<true/>
<key>UISupportedInterfaceOrientations</key>
<array>
    <string>UIInterfaceOrientationPortrait</string>
</array>
```

Rotate UI icons in response to device tilt using DrawnUI's rotation event:
```csharp
Super.RotationChanged += OnRotationChanged;

private void OnRotationChanged(object sender, int rotation)
{
    _buttonSettings.Rotation = rotation;
    _buttonFlash.Rotation = rotation;
}
```

## Permissions

You need to set up permissions for camera, microphone (for video with sound) and storage/gallery access.

### Windows

No specific setup needed.

### Apple

Add to `Platforms/iOS/Info.plist` and `Platforms/MacCatalyst/Info.plist` inside `<dict>`:

```xml
<key>NSCameraUsageDescription</key>
<string>This app uses camera so You could take photos</string>
<key>NSPhotoLibraryAddUsageDescription</key>
<string>We need access to the library to save photos</string>
<key>NSPhotoLibraryUsageDescription</key>
<string>We need access to the library to save photos</string>
```

For video with audio:
```xml
<key>NSMicrophoneUsageDescription</key>
<string>In case You want to save videos with sound</string>
```

For GPS geotagging:
```xml
<key>NSLocationWhenInUseUsageDescription</key>
<string>In case You want to be able to geotag taken photos and videos</string>
```

### Android

Add to `Platforms/Android/AndroidManifest.xml` inside `<manifest>`:

```xml
<uses-permission android:name="android.permission.WRITE_EXTERNAL_STORAGE" />
<uses-permission android:name="android.permission.READ_EXTERNAL_STORAGE" android:maxSdkVersion="32" />
<uses-permission android:name="android.permission.READ_MEDIA_VIDEO" />
<uses-permission android:name="android.permission.READ_MEDIA_IMAGES" />
<uses-permission android:name="android.permission.READ_MEDIA_AUDIO" />
<uses-permission android:name="android.permission.CAMERA" />
```

For video with audio:
```xml
<uses-permission android:name="android.permission.RECORD_AUDIO" />
```

For GPS geotagging:
```xml
<uses-permission android:name="android.permission.ACCESS_FINE_LOCATION" />
```

#### FileProvider Setup (for OpenFileInGallery)

Add inside `<application>` in `AndroidManifest.xml`:

```xml
<provider
    android:name="androidx.core.content.FileProvider"
    android:authorities="${applicationId}.fileprovider"
    android:exported="false"
    android:grantUriPermissions="true">
    <meta-data
        android:name="android.support.FILE_PROVIDER_PATHS"
        android:resource="@xml/file_paths" />
</provider>
```

Create `Platforms/Android/Resources/xml/file_paths.xml`:

```xml
<?xml version="1.0" encoding="utf-8"?>
<paths xmlns:android="http://schemas.android.com/apk/res/android">
    <external-files-path name="my_images" path="Pictures" />
    <external-files-path name="my_movies" path="Movies" />
    <cache-path name="my_cache" path="." />
</paths>
```

### Runtime Permissions

SkiaCamera has built-in permission handling. When you set `IsOn = true`, it automatically checks and requests permissions defined by `NeedPermissionsSet`.

```csharp
// Quick approach
camera.NeedPermissionsSet = NeedPermissions.Camera | NeedPermissions.Gallery | NeedPermissions.Microphone;
camera.IsOn = true;

// Or manual async approach
bool ok = await SkiaCamera.RequestPermissionsAsync(
    NeedPermissions.Camera | NeedPermissions.Gallery | NeedPermissions.Microphone);
if (ok) camera.IsOn = true;
```

## Still Photo Rendering

Reuse existing `ProcessFrame` or `ProcessPreview`-style `Action<DrawableFrame>` code on a captured still photo:

```csharp
private async void OnCaptureSuccess(object sender, CapturedImage captured)
{
    var imageWithOverlay = await CameraControl.RenderCapturedPhotoAsync(
        captured,
        drawOverlay: CameraControl.ProcessFrame,
        useGpu: true);

    captured.Image.Dispose();
    captured.Image = imageWithOverlay;
}
```

Notes:
- `drawOverlay` runs after the still image is rendered and before any optional DrawnUI overlay tree.
- The synthetic `DrawableFrame` uses callback-space width and height for the replayed overlay viewport.
- For rotated stills, `drawOverlay` is replayed using the captured device orientation so reused preview/recording overlay code sees the expected viewport orientation.
- `Scale` defaults to `1f` unless you pass another value through the full overload.
- `IsPreview` is currently `false` for this path.
- Use `createdImage` on the legacy convenience overload: `RenderCapturedPhotoAsync(captured, overlay, createdImage, ...)`.
- Use `configureImage` only on the full overload that also exposes `composeBase` and `drawOverlay`.
- Use named arguments when mixing stages to avoid overload ambiguity.

Use the `composeBase` overload when the still path needs a canvas composition step before overlay drawing:

```csharp
private async void OnCaptureSuccess(object sender, CapturedImage captured)
{
    using var sepiaPaint = new SKPaint { ColorFilter = SKColorFilter.CreateColorMatrix(_sepiaMatrix) };

    var imageWithPreviewStyle = await CameraControl.RenderCapturedPhotoAsync(
        captured,
        composeBase: (canvas, frameImage) =>
        {
            canvas.DrawImage(frameImage, 0, 0, sepiaPaint);
        },
        drawOverlay: CameraControl.ProcessPreview,
        useGpu: true);

    captured.Image.Dispose();
    captured.Image = imageWithPreviewStyle;
}
```

Ordering for the full overload is:
- `configureImage` configures the temporary `SkiaImage`
- `composeBase` composes the rendered still into the destination canvas
- `drawOverlay` draws reusable `DrawableFrame` overlays in replayed callback space based on the captured device orientation
- optional DrawnUI `overlay` renders last

Performance note:
- the extra preparation pass exists only when `composeBase` is supplied
- older compatibility overloads keep the legacy direct-render path and do not spend time on the pre-overlay stage

## Documentation

| Document | Description |
|----------|-------------|
| [Usage Guide](https://github.com/taublast/DrawnUi.Camera/blob/main/docs/usage-guide.md) | Setup, properties, lifecycle, flash, capture, zoom, effects, live processing, permissions, MVVM example, code detection |
| [Video Recording](https://github.com/taublast/DrawnUi.Camera/blob/main/docs/video-recording.md) | Recording, audio control, real-time processing, GPS & metadata, AudioSampleConverter |
| [API Reference](https://github.com/taublast/DrawnUi.Camera/blob/main/docs/api-reference.md) | Properties, methods, events, data classes, enums |
| [Troubleshooting](https://github.com/taublast/DrawnUi.Camera/blob/main/docs/troubleshooting.md) | Common issues, debug tips, best practices, platform notes |
| [AI Agent Guide](https://github.com/taublast/DrawnUi.Camera/blob/main/docs/ai-agent-guide.md) | Integration patterns for AI agents |
| [Pre-Recording](https://github.com/taublast/DrawnUi.Camera/blob/main/PreRecording.md) | Pre-recording buffer feature |

## ToDo

- [ ] Manual camera controls (focus, exposure, ISO, white balance)
- [ ] Android: selfie video mirroring should follow `MirrorSavedSelfiePhoto` like the still (`flipSelfie` in `NativeCamera.Android.cs`) and like Apple does since 1.10.6.151. The Android recording paths (GPU processing in `SkiaCamera.Android.cs`, native MediaRecorder) never mirror front-camera frames, so with `MirrorSavedSelfiePhoto=false` and a mirrored preview (`MirrorPreviewX`) the saved clip does not match the screen.

## References

iOS:
* [Manual Camera Controls in Xamarin.iOS](https://github.com/MicrosoftDocs/xamarin-docs/blob/0506e3bf14b520776fc7d33781f89069bbc57138/docs/ios/user-interface/controls/intro-to-manual-camera-controls.md) by David Britch
