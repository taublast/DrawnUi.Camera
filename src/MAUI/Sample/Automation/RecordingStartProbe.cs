#if IOS || MACCATALYST
using System.Reflection;
using CameraTests.UI;
using CameraTests.Views;
using DrawnUi.Camera;

namespace CameraTests;

/// <summary>TEMP probe: records by itself and discards each clip, the library prints one [RecStart] line per clip.</summary>
public static class RecordingStartProbe
{
    public static void Attach(Window window) => _ = Task.Run(async () =>
    {
        try
        {
            AppCamera cam = null;
            for (var i = 0; i < 600 && cam == null; i++)
            {
                await Task.Delay(100);
                var page = window.Page;
                cam = page?.GetType().GetField("CameraControl", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(page) as AppCamera;
            }

            // however long the prompts stay open: nothing is recorded before the camera is on
            for (var i = 0; cam.State != HardwareState.On; i++)
            {
                if (i % 100 == 0)
                    Console.WriteLine($"[RecStart] waiting for the camera, state {cam.State}, IsOn {cam.IsOn}, "
                        + $"in front {!Super.InBackground}, asks for {cam.NeedPermissionsSet}, "
                        + $"camera {AVFoundation.AVCaptureDevice.GetAuthorizationStatus(AVFoundation.AVAuthorizationMediaType.Video)}, "
                        + $"microphone {AVFoundation.AVCaptureDevice.GetAuthorizationStatus(AVFoundation.AVAuthorizationMediaType.Audio)}");
                await Task.Delay(100);
            }

            Console.WriteLine("[RecStart] camera on");

            foreach (var quality in new[] { VideoQuality.Standard, VideoQuality.High })
            {
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    cam.AudioMode = CameraAudioMode.VideoRecording;
                    cam.CaptureMode = CaptureModeType.Video;
                    cam.VideoQuality = quality;
                });
                await Task.Delay(5000);

                for (var clip = 1; clip <= 4; clip++)
                {
                    Console.WriteLine($"[RecStart] {quality} clip {clip} press");
                    await MainThread.InvokeOnMainThreadAsync(() => cam.StartVideoRecording());
                    await Task.Delay(3000);
                    await MainThread.InvokeOnMainThreadAsync(() => cam.StopVideoRecording(true));
                    await Task.Delay(3000);
                }
            }

            Console.WriteLine("[RecStart] DONE");
        }
        catch (Exception e)
        {
            Console.WriteLine($"[RecStart] FAILED {e}");
        }
    });
}
#endif