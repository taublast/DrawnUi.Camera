using Android.Hardware.Camera2;

namespace DrawnUi.Camera
{
    public partial class NativeCamera
    {
        public class StillPhotoCaptureFinishedCallback : CameraCaptureSession.CaptureCallback
        {
            private readonly NativeCamera _camera;

            public StillPhotoCaptureFinishedCallback(IntPtr handle, Android.Runtime.JniHandleOwnership transfer)
                : base(handle, transfer) { }

            public StillPhotoCaptureFinishedCallback(NativeCamera camera)
            {
                if (camera == null)
                    throw new System.ArgumentNullException("camera");

                this._camera = camera;
            }

            public override void OnCaptureCompleted(CameraCaptureSession session, CaptureRequest request, TotalCaptureResult result)
            {
                //var ControlAfMode = result.Get(CaptureResult.ControlAfMode);

                var meta = _camera.FormsControl.CreateMetadata();
                meta.Vendor = $"{Android.OS.Build.Manufacturer}";
                meta.Model = $"{Android.OS.Build.Model}";

                NativeCamera.FillMetadata(meta, result);

                _camera.FormsControl.CameraDevice.Meta = meta;

                _camera.OnStillResult(meta);
            }

            public override void OnCaptureFailed(CameraCaptureSession session, CaptureRequest request, CaptureFailure failure)
            {
                if (!failure.WasImageCaptured())
                {
                    _camera.OnCaptureError(new System.InvalidOperationException("the camera could not take the picture"));
                    return;
                }

                // the picture still arrives without its result: it then takes the last known values
                _camera.OnStillResult(null);
            }
        }
    }
}
