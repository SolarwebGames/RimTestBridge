using System;
using System.IO;
using HarmonyLib;
using SolarWeb.RimTestBridge.Core;
using UnityEngine;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary><c>ui.captureRect</c>: a screenshot of a cell rect at a fixed framing, with the UI hidden.</summary>
internal static class VisualCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        var rectParams = new[]
        {
            Int("x1", "Rect corner x.", true), Int("z1", "Rect corner z.", true), Int("x2", "Opposite corner x.", true), Int("z2", "Opposite corner z.", true),
            Bool("hideUi", "Hide the UI with vanilla screenshot mode (default true)."), Int("settleFrames", "Frames to wait after framing (default 3)."),
            Int("pixelsPerCell", "Zoom: screen pixels per cell (default: the largest whole number that fits, up to 64). Fix it for baselines shared across screen sizes."),
            Int("maxWidth", "Optional max width in pixels to downscale the cropped PNG."), MapIndex
        };

        registry.RegisterAsync("ui.captureRect", "Frames a cell rect (x1, z1, x2, z2), hides the UI, captures the screen and crops to the rect. Restores the camera and UI afterwards. Returns base64 PNG, and the path when save=true or path is given.", ctx =>
        {
            string? path = ctx.GetString("path");
            bool includeData = ctx.GetBool("includeData", true);
            return new CaptureRectContinuation(ctx, png =>
            {
                if (path != null) WritePng(path, png);
                return new { bytes = png.Length, path, framing = CaptureRectContinuation.LastFraming, base64 = includeData ? Convert.ToBase64String(png) : null };
            });
        }, Append(rectParams, Str("path", "Also save the PNG here."), Bool("includeData", "Include base64 data (default true).")));
    }

    private static BridgeParam[] Append(BridgeParam[] a, params BridgeParam[] b)
    {
        var all = new BridgeParam[a.Length + b.Length];
        a.CopyTo(all, 0);
        b.CopyTo(all, a.Length);
        return all;
    }

    private static void WritePng(string path, byte[] png)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllBytes(path, png);
    }

    private static Texture2D Decode(byte[] png)
    {
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!ImageConversion.LoadImage(tex, png))
            throw new BridgeCommandException("INVALID_IMAGE", "Could not decode the PNG.");
        return tex;
    }

    /// <summary>Frames the rect, hides the UI, waits for it to render, captures, crops, restores.</summary>
    private sealed class CaptureRectContinuation : ICancellableContinuation
    {
        private readonly Func<byte[], object> finish;
        private readonly int ppc;
        private readonly float targetSize;

        /// <summary>Framing numbers of the last capture, returned for diagnosing size or offset changes.</summary>
        internal static object? LastFraming;
        private readonly CellRect rect;
        private readonly int settleFrames;
        private readonly int? maxWidth;
        private readonly Vector3 savedPos;
        private readonly float savedSize;
        private readonly bool savedScreenshotMode;
        private readonly Map? savedMap;
        private int frame;
        private bool requested;
        private bool done;
        private byte[]? png;
        private string? error;
        private bool restored;

        public CaptureRectContinuation(CommandContext ctx, Func<byte[], object> finish)
        {
            this.finish = finish;
            Map map = ctx.RequireMap();
            rect = ctx.RequireRect(map);
            settleFrames = Math.Max(1, ctx.GetInt("settleFrames", 3)!.Value);
            maxWidth = ctx.GetInt("maxWidth");
            bool hideUi = ctx.GetBool("hideUi", true);

            savedMap = Find.CurrentMap;
            savedPos = Traverse.Create(Find.CameraDriver).Field("rootPos").GetValue<Vector3>();
            savedSize = Find.CameraDriver.RootSize;
            savedScreenshotMode = Find.UIRoot.screenshotMode.Active;

            if (Find.CurrentMap != map) Current.Game.CurrentMap = map;
            // Orthographic camera: pixels per cell = screen height / (2 * rootSize). Frame the rect with
            // a whole number of pixels per cell, so every capture of it has exactly the same size.
            float aspect = Screen.height > 0 ? (float)Screen.width / Screen.height : 16f / 9f;
            float fitSize = Math.Max(rect.Height / 2f, rect.Width / 2f / aspect) * 1.08f + 0.5f;
            int fitPpc = Math.Max(4, (int)Math.Floor(Screen.height / (2f * fitSize)));
            // The camera won't zoom in past sizeRange.min (it eases back to it), so never ask for more.
            var range = Find.CameraDriver.config.sizeRange;
            fitPpc = Math.Max(1, Math.Min(fitPpc, (int)Math.Floor(Screen.height / (2f * range.min))));
            ppc = Math.Min(ctx.GetInt("pixelsPerCell") ?? Math.Min(fitPpc, 64), fitPpc);
            var center = new Vector3(rect.minX + rect.Width / 2f, 0f, rect.minZ + rect.Height / 2f);
            targetSize = Screen.height / (2f * ppc);
            Find.CameraDriver.SetRootPosAndSize(center, targetSize);
            if (hideUi) Find.UIRoot.screenshotMode.Active = true;
        }

        public bool Step(out object? result)
        {
            result = null;
            // Wait at least settleFrames, and until the camera really is at the target zoom (max ~2 s).
            if (frame++ < settleFrames) return false;
            if (!requested && Math.Abs(Find.CameraDriver.RootSize - targetSize) > 0.001f && frame < settleFrames + 120)
            {
                Find.CameraDriver.SetRootPosAndSize(new Vector3(rect.minX + rect.Width / 2f, 0f, rect.minZ + rect.Height / 2f), targetSize);
                return false;
            }
            if (!requested)
            {
                requested = true;
                ScreenshotService.Request((b, e) => { png = b; error = e; done = true; });
                return false;
            }
            if (!done) return false;
            try
            {
                if (png == null) throw new BridgeCommandException("SCREENSHOT_FAILED", error ?? "unknown error");
                byte[] cropped = Crop(png);
                Restore();
                result = finish(cropped);
                return true;
            }
            finally { Restore(); }
        }

        public void OnCancelled() => Restore();

        private void Restore()
        {
            if (restored) return;
            restored = true;
            try
            {
                Find.UIRoot.screenshotMode.Active = savedScreenshotMode;
                if (savedMap != null && Find.Maps.Contains(savedMap) && Find.CurrentMap != savedMap) Current.Game.CurrentMap = savedMap;
                Find.CameraDriver.SetRootPosAndSize(savedPos, savedSize);
            }
            catch { }
        }

        /// <summary>Crops the full-screen capture to the rect's projection on screen.</summary>
        private byte[] Crop(byte[] fullPng)
        {
            Texture2D full = Decode(fullPng);
            Camera cam = Find.Camera;
            // Size from the rect and the camera's actual pixels per cell; position from the projected centre.
            float sx = Screen.width > 0 ? (float)full.width / Screen.width : 1f;
            float sy = Screen.height > 0 ? (float)full.height / Screen.height : 1f;
            float ppcNow = ppc; // the size is set from the integer target, so every capture of a rect matches
            LastFraming = new { pixelsPerCell = ppc, rootSize = Find.CameraDriver.RootSize, cameraPpc = Screen.height / (2f * Find.CameraDriver.RootSize), screen = new { Screen.width, Screen.height }, capture = new { full.width, full.height } };
            Vector3 c = cam.WorldToScreenPoint(new Vector3(rect.minX + rect.Width / 2f, 0f, rect.minZ + rect.Height / 2f));
            int w = Mathf.Clamp(Mathf.RoundToInt(rect.Width * ppcNow * sx), 1, full.width);
            int h = Mathf.Clamp(Mathf.RoundToInt(rect.Height * ppcNow * sy), 1, full.height);
            int x0 = Mathf.Clamp(Mathf.RoundToInt(c.x * sx - w / 2f), 0, full.width - w);
            int y0 = Mathf.Clamp(Mathf.RoundToInt(c.y * sy - h / 2f), 0, full.height - h);
            Color32[] src = full.GetPixels32();
            var dst = new Color32[w * h];
            for (int row = 0; row < h; row++)
                Array.Copy(src, (y0 + row) * full.width + x0, dst, row * w, w);
            if (maxWidth is > 0 && w > maxWidth.Value)
            {
                var rgba = new byte[w * h * 4];
                for (int i = 0; i < dst.Length; i++)
                {
                    rgba[i * 4] = dst[i].r;
                    rgba[i * 4 + 1] = dst[i].g;
                    rgba[i * 4 + 2] = dst[i].b;
                    rgba[i * 4 + 3] = dst[i].a;
                }
                byte[] scaled = ScreenshotService.DownscaleRgba(rgba, w, h, maxWidth.Value, out int nw, out int nh);
                return ImageConversion.EncodeArrayToPNG(scaled, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, (uint)nw, (uint)nh);
            }
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.SetPixels32(dst);
            tex.Apply();
            return ImageConversion.EncodeToPNG(tex);
        }
    }
}
