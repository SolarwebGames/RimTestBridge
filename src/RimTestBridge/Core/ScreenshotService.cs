using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityStubs.Rendering;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Captures the game window to PNG bytes. RimWorld 1.7's renderer can only read the screen at the
/// end of a rendered frame, so a capture is requested from the engine's screen-capture backend on
/// one frame and read back on a later one. Main thread only.
/// Reading goes through a WaitForEndOfFrame coroutine on Root, the route the engine supports.
/// </summary>
public static class ScreenshotService
{
    private sealed class Pending
    {
        public required Action<byte[]?, string?> Callback { get; init; }
        public string? SavePath { get; init; }
        public int? MaxWidth { get; init; }
        public int RequestedFrame { get; init; }
    }

    private const int GiveUpAfterFrames = 600;
    private static readonly List<Pending> pending = new();

    public static int PendingCount => pending.Count;

    /// <summary>
    /// Requests a capture. <paramref name="callback"/> runs on the main thread with the PNG bytes
    /// (or null and an error) a frame or two later. With <paramref name="savePath"/>, the PNG is also written there.
    /// </summary>
    public static void Request(Action<byte[]?, string?> callback, string? savePath = null, int? maxWidth = null)
    {
        var backend = ScreenCaptureBackend.Current;
        if (backend == null)
        {
            callback(null, "The renderer has no screen-capture backend (headless?).");
            return;
        }
        pending.Add(new Pending { Callback = callback, SavePath = savePath, MaxWidth = maxWidth is > 0 ? maxWidth : null, RequestedFrame = Time.frameCount });
        backend.RequestCapture();
        ForceRedraw();
        if (!routineRunning)
        {
            routineRunning = true;
            Current.Root.StartCoroutine(CaptureRoutine());
        }
    }

    private static bool routineRunning;
    private static int endOfFrameResumes;
    private static int readFailures;

    private static readonly System.Reflection.MethodInfo? RequestRedrawMethod =
        HarmonyLib.AccessTools.Method(typeof(Waylith.EngineApplication), "OnMainRedrawRequested");

    /// <summary>
    /// The engine only renders while the window is visible (not occluded or minimized). A redraw
    /// request makes it render the next frame anyway, so captures work with the game in the background.
    /// </summary>
    private static void ForceRedraw()
    {
        try
        {
            var app = Waylith.EngineApplication.Instance;
            if (app != null) RequestRedrawMethod?.Invoke(app, null);
        }
        catch { }
    }

    private static string ScreenGpu()
    {
        try
        {
            var rt = HarmonyLib.Traverse.Create(ScreenCaptureBackend.Current).Field("_screen").GetValue<RenderTexture>();
            return rt == null ? "noScreen" : (HarmonyLib.Traverse.Create(rt).Property("GpuTexture").GetValue() != null ? $"{rt.width}x{rt.height}" : "noGpu");
        }
        catch (Exception ex) { return ex.GetType().Name; }
    }

    private static string Diagnostics()
    {
        var b = ScreenCaptureBackend.Current;
        string canCapture = "?";
        try { canCapture = HarmonyLib.Traverse.Create(b).Property("CanCapture").GetValue()?.ToString() ?? "null"; } catch { }
        return $"backend={b?.GetType().Name ?? "null"}, canCapture={canCapture}, endOfFrameResumes={endOfFrameResumes}, readFailures={readFailures}, screenTexture={ScreenGpu()}, frame={Time.frameCount}";
    }

    /// <summary>
    /// Waiting on WaitForEndOfFrame both arms the renderer's capture pass and resumes us inside the
    /// host's end-of-frame step, the only point where the backend can read the presented image.
    /// </summary>
    private static System.Collections.IEnumerator CaptureRoutine()
    {
        try
        {
            while (pending.Count > 0)
            {
                ScreenCaptureBackend.Current?.RequestCapture();
                ForceRedraw();
                yield return new WaitForEndOfFrame();
                endOfFrameResumes++;
                OnEndOfFrame();
            }
        }
        finally
        {
            routineRunning = false;
        }
    }

    /// <summary>Called once per frame (mid-frame) by the bootstrap: keeps a capture requested and times out stale requests.</summary>
    internal static void Update()
    {
        if (pending.Count == 0) return;
        ScreenCaptureBackend.Current?.RequestCapture();
        ForceRedraw();
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            if (Time.frameCount - pending[i].RequestedFrame <= GiveUpAfterFrames) continue;
            var p = pending[i];
            pending.RemoveAt(i);
            Invoke(p, null, $"The screen could not be read within {GiveUpAfterFrames} frames (the window must not be minimized). [{Diagnostics()}]");
        }
    }

    /// <summary>Reads the screen if this end-of-frame has a capture; serves every waiting request.</summary>
    internal static void OnEndOfFrame()
    {
        if (pending.Count == 0) return;
        var backend = ScreenCaptureBackend.Current;
        if (backend == null || !backend.TryReadScreen(out byte[] rgba, out int width, out int height)) { readFailures++; return; }

        var served = pending.ToArray();
        pending.Clear();
        byte[]? fullPng = null;
        string? fullError = null;
        var scaledCache = new Dictionary<int, (byte[]? png, string? err)>();

        foreach (var p in served)
        {
            byte[]? png;
            string? error;
            if (p.MaxWidth.HasValue && p.MaxWidth.Value < width)
            {
                if (!scaledCache.TryGetValue(p.MaxWidth.Value, out var entry))
                {
                    try
                    {
                        byte[] resized = DownscaleRgba(rgba, width, height, p.MaxWidth.Value, out int nw, out int nh);
                        entry = (ImageConversion.EncodeArrayToPNG(resized, GraphicsFormat.R8G8B8A8_UNorm, (uint)nw, (uint)nh), null);
                    }
                    catch (Exception ex) { entry = (null, "PNG encoding failed: " + ex.Message); }
                    scaledCache[p.MaxWidth.Value] = entry;
                }
                (png, error) = entry;
            }
            else
            {
                if (fullPng == null && fullError == null)
                {
                    try { fullPng = ImageConversion.EncodeArrayToPNG(rgba, GraphicsFormat.R8G8B8A8_UNorm, (uint)width, (uint)height); }
                    catch (Exception ex) { fullError = "PNG encoding failed: " + ex.Message; }
                }
                png = fullPng;
                error = fullError;
            }

            if (png != null && p.SavePath != null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(p.SavePath)!);
                    File.WriteAllBytes(p.SavePath, png);
                }
                catch (Exception ex) { Invoke(p, null, "Could not save screenshot: " + ex.Message); continue; }
            }
            Invoke(p, png, error);
        }
    }

    internal static byte[] DownscaleRgba(byte[] src, int srcW, int srcH, int maxWidth, out int dstW, out int dstH)
    {
        dstW = Math.Max(1, Math.Min(maxWidth, srcW));
        dstH = Math.Max(1, (int)Math.Round(srcH * ((double)dstW / srcW)));
        var dst = new byte[dstW * dstH * 4];
        double scaleX = (double)srcW / dstW;
        double scaleY = (double)srcH / dstH;

        for (int y = 0; y < dstH; y++)
        {
            double sy = (y + 0.5) * scaleY - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            double fy = Math.Clamp(sy - y0, 0, 1);

            for (int x = 0; x < dstW; x++)
            {
                double sx = (x + 0.5) * scaleX - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                double fx = Math.Clamp(sx - x0, 0, 1);

                int i00 = (y0 * srcW + x0) * 4;
                int i10 = (y0 * srcW + x1) * 4;
                int i01 = (y1 * srcW + x0) * 4;
                int i11 = (y1 * srcW + x1) * 4;
                int di = (y * dstW + x) * 4;

                for (int c = 0; c < 4; c++)
                {
                    double top = src[i00 + c] + (src[i10 + c] - src[i00 + c]) * fx;
                    double bot = src[i01 + c] + (src[i11 + c] - src[i01 + c]) * fx;
                    dst[di + c] = (byte)Math.Clamp((int)Math.Round(top + (bot - top) * fy), 0, 255);
                }
            }
        }
        return dst;
    }

    private static void Invoke(Pending p, byte[]? bytes, string? error)
    {
        try { p.Callback(bytes, error); }
        catch (Exception ex) { Log.Warning("[RimTestBridge] screenshot callback: " + ex.Message); }
    }
}
