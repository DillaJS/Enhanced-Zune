using System;
using System.Collections;
using System.ComponentModel;
using Microsoft.Iris;
using Microsoft.Iris.Render;

namespace EnhancedZune.Libmpv
{
    // Only the size members are transplanted. These declarations bind the existing adapter members.
    public static class ShellBridge
    {
        private static object transport;
        private static volatile bool owned;
        private static bool closing, published;
        private static VideoStream ownedStream;
        private static object ownedRenderStream;
        private static object Read(object obj, string name) { throw new NotImplementedException(); }
        private static object Member(object instance, string name) { throw new NotImplementedException(); }
        private static object Call(object obj, string name, object[] args) { throw new NotImplementedException(); }
        private static ArrayList CopyItems(object source, int bound) { throw new NotImplementedException(); }
        private static bool True(object value) { throw new NotImplementedException(); }
        private static void Log(string kind, string text) { throw new NotImplementedException(); }

        private static VideoStream sizeRefreshStream;
        private static IVideoStream sizeRefreshRenderer;
        private static Window sizeRefreshWindow;
        private static int sizeRefreshWidth, sizeRefreshHeight, sizeRefreshAspectWidth, sizeRefreshAspectHeight;
        private static bool sizeRefreshQueued;

        private static void StartVideoSizeRefresh()
        {
            try
            {
                if (ownedStream == null || object.ReferenceEquals(sizeRefreshStream, ownedStream)) return;
                StopVideoSizeRefresh();
                IVideoStream renderer = ownedRenderStream as IVideoStream;
                if (renderer == null) return;
                sizeRefreshWindow = Application.Window;
                sizeRefreshStream = ownedStream;
                sizeRefreshRenderer = renderer;
                sizeRefreshWidth = renderer.ContentWidth;
                sizeRefreshHeight = renderer.ContentHeight;
                sizeRefreshAspectWidth = renderer.ContentAspectWidth;
                sizeRefreshAspectHeight = renderer.ContentAspectHeight;
                renderer.InvalidateContentEvent += OnVideoSizeInputChanged;
                sizeRefreshWindow.PropertyChanged += OnVideoSizeWindowChanged;
            }
            catch (Exception error)
            {
                StopVideoSizeRefresh();
                Log("VIDEO_SIZE_REFRESH_START", error.Message);
            }
        }

        private static void StopVideoSizeRefresh()
        {
            if (sizeRefreshRenderer != null) sizeRefreshRenderer.InvalidateContentEvent -= OnVideoSizeInputChanged;
            if (sizeRefreshWindow != null) sizeRefreshWindow.PropertyChanged -= OnVideoSizeWindowChanged;
            sizeRefreshRenderer = null;
            sizeRefreshWindow = null;
            sizeRefreshStream = null;
            sizeRefreshQueued = false;
        }

        private static void OnVideoSizeInputChanged()
        {
            IVideoStream renderer = sizeRefreshRenderer;
            if (renderer == null) return;
            int width = renderer.ContentWidth, height = renderer.ContentHeight;
            int aspectWidth = renderer.ContentAspectWidth, aspectHeight = renderer.ContentAspectHeight;
            if (width == sizeRefreshWidth && height == sizeRefreshHeight &&
                aspectWidth == sizeRefreshAspectWidth && aspectHeight == sizeRefreshAspectHeight) return;
            sizeRefreshWidth = width;
            sizeRefreshHeight = height;
            sizeRefreshAspectWidth = aspectWidth;
            sizeRefreshAspectHeight = aspectHeight;
            QueueVideoSizeRefresh();
        }

        private static void OnVideoSizeWindowChanged(object sender, PropertyChangedEventArgs args)
        {
            if (object.ReferenceEquals(sender, sizeRefreshWindow) &&
                (args.PropertyName == "WindowState" || args.PropertyName == "Visible")) QueueVideoSizeRefresh();
        }

        private static void QueueVideoSizeRefresh()
        {
            if (sizeRefreshQueued || sizeRefreshStream == null || closing) return;
            try
            {
                sizeRefreshQueued = true;
                Application.DeferredInvoke(RefreshVideoSize, sizeRefreshStream);
            }
            catch (Exception error)
            {
                sizeRefreshQueued = false;
                Log("VIDEO_SIZE_REFRESH_QUEUE", error.Message);
            }
        }

        private static void RefreshVideoSize(object streamToken)
        {
            if (!object.ReferenceEquals(streamToken, sizeRefreshStream)) return;
            sizeRefreshQueued = false;
            try
            {
                VideoStream stream = sizeRefreshStream;
                if (!owned || closing || !published || transport == null ||
                    !object.ReferenceEquals(stream, ownedStream) || !object.ReferenceEquals(stream, Read(transport, "VideoStream")) ||
                    True(Read(transport, "IsDisposed")) || !True(Read(transport, "PlayingVideo")) ||
                    !sizeRefreshWindow.Visible || sizeRefreshWindow.WindowState == Microsoft.Iris.WindowState.Minimized ||
                    sizeRefreshWindow.ClientSize.Width <= 0 || sizeRefreshWindow.ClientSize.Height <= 0) return;

                object size = Read(transport, "ZoomScaleFactor");
                if (!(size is int) || (int)size <= 0 || stream.ContentHeight <= 0 ||
                    stream.ContentAspectWidth <= 0 || stream.ContentAspectHeight <= 0) return;
                int zoom = (int)size;
                long restoredWidth = zoom * ((long)stream.ContentHeight * stream.ContentAspectWidth / stream.ContentAspectHeight);
                long restoredHeight = (long)zoom * stream.ContentHeight;

                foreach (object portal in CopyItems(Member(stream, "_clients"), 128))
                {
                    if (portal.GetType().FullName != "Microsoft.Iris.ViewItems.Video" ||
                        !object.Equals(Member(portal, "Name"), "Video") ||
                        !object.ReferenceEquals(Member(portal, "VideoStream"), stream) ||
                        !True(Member(portal, "IsZoned"))) continue;
                    object constraint = Member(portal, "Parent");
                    if (!object.Equals(Member(constraint, "Name"), "VideoConstraint")) continue;
                    object maximum = Member(constraint, "MaximumSizeObject");
                    if (!(maximum is Size)) continue;
                    Size cap = (Size)maximum;
                    if (cap.Width <= 0 || cap.Height <= 0 ||
                        (cap.Width >= restoredWidth && cap.Height >= restoredHeight)) continue;

                    // Run the original sizing callback after the real source returns.
                    Call(transport, "FirePropertyChanged", new object[] { "VideoStream" });
                    return;
                }
            }
            catch (Exception error)
            {
                Log("VIDEO_SIZE_REFRESH", error.Message);
            }
        }
    }
}
