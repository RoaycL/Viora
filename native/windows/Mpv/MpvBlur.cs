#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
using System.Collections.Generic;

namespace Viora.WinUI.Mpv;

/// <summary>
/// Frosted glass for popups over the video, drawn into mpv's own frame.
///
/// XAML acrylic cannot do this: a SwapChainPanel's picture is composed outside the XAML
/// compositor, so an AcrylicBrush over it samples nothing and shows a flat dark tint. Instead the
/// renderer blurs the areas under the open popups after mpv drew the frame and before it is
/// presented, and the popups themselves are only lightly tinted.
///
/// The blur is a pyramid made of linear-filtered framebuffer blits (halve four times, then double
/// back up): no shaders, so it works on ES 3 contexts, WARP and the HDR surface alike. Corners
/// outside the popup's rounded outline get the sharp pixels back from a copy, row by row.
/// Runs on the render thread with the GL context current; restores the GL state it touches.
/// </summary>
internal sealed unsafe class MpvBlur : IDisposable
{
    /// <summary>An area in output pixels, top-left origin, with the popup's corner radius in pixels.</summary>
    internal readonly record struct Area(int X, int Y, int Width, int Height, int Radius);

    private const int Levels = 4;
    private const uint Framebuffer = 0x8D40, ReadFramebuffer = 0x8CA8, DrawFramebuffer = 0x8CA9, Renderbuffer = 0x8D41,
        ColorAttachment0 = 0x8CE0, Rgb10A2 = 0x8059, ColorBufferBit = 0x4000, Linear = 0x2601, Nearest = 0x2600,
        ScissorTest = 0x0C11, FramebufferComplete = 0x8CD5, ReadFramebufferBinding = 0x8CAA,
        DrawFramebufferBinding = 0x8CA6, RenderbufferBinding = 0x8CA7;

    private readonly delegate* unmanaged[Stdcall]<int, uint*, void> _genFramebuffers, _deleteFramebuffers, _genRenderbuffers, _deleteRenderbuffers;
    private readonly delegate* unmanaged[Stdcall]<uint, uint, void> _bindFramebuffer, _bindRenderbuffer;
    private readonly delegate* unmanaged[Stdcall]<uint, uint, int, int, void> _renderbufferStorage;
    private readonly delegate* unmanaged[Stdcall]<uint, uint, uint, uint, void> _framebufferRenderbuffer;
    private readonly delegate* unmanaged[Stdcall]<uint, uint> _checkFramebufferStatus;
    private readonly delegate* unmanaged[Stdcall]<int, int, int, int, int, int, int, int, uint, uint, void> _blit;
    private readonly delegate* unmanaged[Stdcall]<uint, byte> _isEnabled;
    private readonly delegate* unmanaged[Stdcall]<uint, void> _enable, _disable;
    private readonly delegate* unmanaged[Stdcall]<uint, int*, void> _getIntegerv;

    /// <summary>One area's buffers: [0] a sharp copy for the corners, [1..Levels] the pyramid.</summary>
    private sealed class Slot
    {
        public int Width, Height;
        public readonly uint[] Fbo = new uint[Levels + 1];
        public readonly uint[] Rb = new uint[Levels + 1];
        public readonly (int W, int H)[] Size = new (int, int)[Levels + 1];
    }

    private readonly List<Slot> _slots = [];

    private MpvBlur(IntPtr[] f)
    {
        _genFramebuffers = (delegate* unmanaged[Stdcall]<int, uint*, void>)f[0];
        _deleteFramebuffers = (delegate* unmanaged[Stdcall]<int, uint*, void>)f[1];
        _genRenderbuffers = (delegate* unmanaged[Stdcall]<int, uint*, void>)f[2];
        _deleteRenderbuffers = (delegate* unmanaged[Stdcall]<int, uint*, void>)f[3];
        _bindFramebuffer = (delegate* unmanaged[Stdcall]<uint, uint, void>)f[4];
        _bindRenderbuffer = (delegate* unmanaged[Stdcall]<uint, uint, void>)f[5];
        _renderbufferStorage = (delegate* unmanaged[Stdcall]<uint, uint, int, int, void>)f[6];
        _framebufferRenderbuffer = (delegate* unmanaged[Stdcall]<uint, uint, uint, uint, void>)f[7];
        _checkFramebufferStatus = (delegate* unmanaged[Stdcall]<uint, uint>)f[8];
        _blit = (delegate* unmanaged[Stdcall]<int, int, int, int, int, int, int, int, uint, uint, void>)f[9];
        _isEnabled = (delegate* unmanaged[Stdcall]<uint, byte>)f[10];
        _enable = (delegate* unmanaged[Stdcall]<uint, void>)f[11];
        _disable = (delegate* unmanaged[Stdcall]<uint, void>)f[12];
        _getIntegerv = (delegate* unmanaged[Stdcall]<uint, int*, void>)f[13];
    }

    /// <summary>Null when the context lacks a scaling framebuffer blit (an ES 2 context).</summary>
    public static MpvBlur? TryCreate()
    {
        string[] names =
        [
            "glGenFramebuffers", "glDeleteFramebuffers", "glGenRenderbuffers", "glDeleteRenderbuffers", "glBindFramebuffer",
            "glBindRenderbuffer", "glRenderbufferStorage", "glFramebufferRenderbuffer", "glCheckFramebufferStatus",
            "glBlitFramebuffer", "glIsEnabled", "glEnable", "glDisable", "glGetIntegerv",
        ];
        var f = new IntPtr[names.Length];
        for (int i = 0; i < names.Length; i++)
            if ((f[i] = AngleNative.GetProcAddress(names[i])) == IntPtr.Zero) return null;
        return new MpvBlur(f);
    }

    /// <summary>
    /// Blurs <paramref name="areas"/> (in <paramref name="outW"/>×<paramref name="outH"/> output pixels) in the
    /// bound default framebuffer, which is <paramref name="fboW"/>×<paramref name="fboH"/>. False when the
    /// driver refused a buffer; the caller then stops asking.
    /// </summary>
    public bool Apply(IReadOnlyList<Area> areas, int fboW, int fboH, int outW, int outH, bool flipY)
    {
        int read, draw, renderbuffer;
        _getIntegerv(ReadFramebufferBinding, &read);
        _getIntegerv(DrawFramebufferBinding, &draw);
        _getIntegerv(RenderbufferBinding, &renderbuffer);
        bool scissor = _isEnabled(ScissorTest) != 0;
        if (scissor) _disable(ScissorTest);
        bool ok = true;
        try
        {
            double sx = (double)fboW / Math.Max(1, outW), sy = (double)fboH / Math.Max(1, outH);
            for (int i = 0; i < areas.Count && ok; i++)
            {
                var a = areas[i];
                int x0 = Math.Clamp((int)Math.Round(a.X * sx), 0, fboW), x1 = Math.Clamp((int)Math.Round((a.X + a.Width) * sx), 0, fboW);
                int y0 = Math.Clamp((int)Math.Round(a.Y * sy), 0, fboH), y1 = Math.Clamp((int)Math.Round((a.Y + a.Height) * sy), 0, fboH);
                int w = x1 - x0, h = y1 - y0;
                if (w < 16 || h < 16) continue;
                // ANGLE's surface on the D3D11 back buffer keeps D3D's top-down rows, so mpv's unflipped
                // output has GL row 0 at the top of the screen (checked on the CI frame read-back).
                bool topDown = !flipY;
                int gy = topDown ? y0 : fboH - y1;
                int radius = Math.Min((int)Math.Round(a.Radius * Math.Min(sx, sy)), Math.Min(w, h) / 2);
                ok = Blur(i, x0, gy, w, h, radius, topDown);
            }
        }
        finally
        {
            _bindFramebuffer(ReadFramebuffer, (uint)read);
            _bindFramebuffer(DrawFramebuffer, (uint)draw);
            _bindRenderbuffer(Renderbuffer, (uint)renderbuffer);
            if (scissor) _enable(ScissorTest);
        }
        return ok;
    }

    private bool Blur(int index, int x, int y, int w, int h, int radius, bool topDown)
    {
        if (Prepare(index, w, h) is not { } slot) return false;
        // The sharp copy, only needed to give the corners back.
        if (radius > 0)
        {
            _bindFramebuffer(ReadFramebuffer, 0);
            _bindFramebuffer(DrawFramebuffer, slot.Fbo[0]);
            _blit(x, y, x + w, y + h, 0, 0, w, h, ColorBufferBit, Nearest);
        }
        // Down: the frame → ½ → ¼ → ⅛ → 1/16, each blit a 2×2 average.
        for (int level = 1; level <= Levels; level++)
        {
            var (dw, dh) = slot.Size[level];
            _bindFramebuffer(ReadFramebuffer, level == 1 ? 0u : slot.Fbo[level - 1]);
            _bindFramebuffer(DrawFramebuffer, slot.Fbo[level]);
            if (level == 1) _blit(x, y, x + w, y + h, 0, 0, dw, dh, ColorBufferBit, Linear);
            else
            {
                var (sw, sh) = slot.Size[level - 1];
                _blit(0, 0, sw, sh, 0, 0, dw, dh, ColorBufferBit, Linear);
            }
        }
        // Up again one step at a time, so the result is soft instead of blocky.
        for (int level = Levels; level >= 1; level--)
        {
            var (sw, sh) = slot.Size[level];
            _bindFramebuffer(ReadFramebuffer, slot.Fbo[level]);
            if (level == 1)
            {
                _bindFramebuffer(DrawFramebuffer, 0);
                _blit(0, 0, sw, sh, x, y, x + w, y + h, ColorBufferBit, Linear);
            }
            else
            {
                var (dw, dh) = slot.Size[level - 1];
                _bindFramebuffer(DrawFramebuffer, slot.Fbo[level - 1]);
                _blit(0, 0, sw, sh, 0, 0, dw, dh, ColorBufferBit, Linear);
            }
        }
        if (radius <= 0) return true;
        // Outside the rounded corners the picture stays sharp: row by row, the part beyond the arc.
        _bindFramebuffer(ReadFramebuffer, slot.Fbo[0]);
        _bindFramebuffer(DrawFramebuffer, 0);
        for (int i = 0; i < radius; i++)
        {
            double d = radius - i - 0.5;
            int n = (int)Math.Ceiling(radius - Math.Sqrt(Math.Max(0, radius * (double)radius - d * d)));
            if (n <= 0) continue;
            // Screen row i from the top and from the bottom, as GL rows inside the area.
            foreach (var row in new[] { topDown ? i : h - 1 - i, topDown ? h - 1 - i : i })
            {
                _blit(0, row, n, row + 1, x, y + row, x + n, y + row + 1, ColorBufferBit, Nearest);
                _blit(w - n, row, w, row + 1, x + w - n, y + row, x + w, y + row + 1, ColorBufferBit, Nearest);
            }
        }
        return true;
    }

    private Slot? Prepare(int index, int w, int h)
    {
        while (_slots.Count <= index) _slots.Add(new Slot());
        var slot = _slots[index];
        if (slot.Width == w && slot.Height == h) return slot;
        Free(slot);
        slot.Size[0] = (w, h);
        for (int level = 1; level <= Levels; level++)
            slot.Size[level] = (Math.Max(1, (slot.Size[level - 1].W + 1) / 2), Math.Max(1, (slot.Size[level - 1].H + 1) / 2));
        fixed (uint* fbo = slot.Fbo) _genFramebuffers(Levels + 1, fbo);
        fixed (uint* rb = slot.Rb) _genRenderbuffers(Levels + 1, rb);
        for (int level = 0; level <= Levels; level++)
        {
            _bindRenderbuffer(Renderbuffer, slot.Rb[level]);
            _renderbufferStorage(Renderbuffer, Rgb10A2, slot.Size[level].W, slot.Size[level].H);
            _bindFramebuffer(Framebuffer, slot.Fbo[level]);
            _framebufferRenderbuffer(Framebuffer, ColorAttachment0, Renderbuffer, slot.Rb[level]);
            if (_checkFramebufferStatus(Framebuffer) != FramebufferComplete)
            {
                MpvTrace.Write($"popup blur: framebuffer {level} incomplete");
                Free(slot);
                return null;
            }
        }
        (slot.Width, slot.Height) = (w, h);
        return slot;
    }

    private void Free(Slot slot)
    {
        if (slot.Fbo[0] != 0 || slot.Fbo[Levels] != 0)
        {
            fixed (uint* fbo = slot.Fbo) _deleteFramebuffers(Levels + 1, fbo);
            fixed (uint* rb = slot.Rb) _deleteRenderbuffers(Levels + 1, rb);
        }
        Array.Clear(slot.Fbo);
        Array.Clear(slot.Rb);
        slot.Width = slot.Height = 0;
    }

    /// <summary>Only with the GL context still current.</summary>
    public void Dispose()
    {
        foreach (var slot in _slots) Free(slot);
        _slots.Clear();
    }
}
#endif
