#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Viora.WinUI.Mpv;

/// <summary>UI-thread owner of decoded sheets. Only the latest pointer and key targets can request work.</summary>
internal sealed class PlayerPreview(IPreviews source) : IDisposable
{
    // Count in-flight decodes as well as displayed images. This is a pixel cap, not a measurement of GPU bytes.
    internal const ulong MaxPixels = 24UL * 1024 * 1024;
#if DEBUG
    internal ulong Budget { get; set; } = MaxPixels;
    internal Func<uint, Task>? BeforeDecode { get; set; }
    internal bool WaitingForPixels(uint sheet) => _waiting.ContainsKey(sheet);
    internal bool Idle => _reading.Count == 0 && _waiting.Count == 0;
#else
    private const ulong Budget = MaxPixels;
#endif
    private sealed record Sheet(SoftwareBitmapSource Image, uint Width, uint Height);
    private readonly Dictionary<uint, Sheet> _ready = [];
    private readonly HashSet<uint> _reading = [];
    // Keep only the cost of a visible sheet waiting for a stale decode or
    // another thumb to release pixels. Do not pin the decoder or encoded bytes.
    private readonly Dictionary<uint, ulong> _waiting = [];
    private readonly Dictionary<PreviewThumb, PreviewCell> _wanted = [];
    private uint? _ahead;
    private bool _gone;
    private long _retryAfter;
    private static long _total;
    public static long ActivePixels => Interlocked.Read(ref _total);
    internal ulong Pixels { get; private set; }
    private void Account(long delta)
    {
        Pixels = checked((ulong)((long)Pixels + delta));
        Interlocked.Add(ref _total, delta);
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct MemoryStatus { public uint Length, Load; }

    private static long _nextSample;
    private static bool _pressure;

    internal static bool UnderPressure()
    {
        long now = Environment.TickCount64;
        if (now < _nextSample) return _pressure;
        _nextSample = now + 500;
        // MEMORYSTATUSEX starts with dwLength and dwMemoryLoad. GC load can
        // remain stale until the next collection even after pressure subsides.
        var status = new MemoryStatus { Length = 64 };
        return _pressure = GlobalMemoryStatusEx(ref status) && status.Load >= 95;
    }

    internal void Show(PreviewThumb view, double seconds)
    {
        if (_gone) return;
        if (Environment.TickCount64 < _retryAfter || UnderPressure()) { Clear(); return; }
        var cell = source.Cell((long)(seconds * 1000));
        _wanted.TryGetValue(view, out var last);
        _wanted[view] = cell;
        if (last is null || last.Sheet != cell.Sheet)
        {
            view.Blank(); // Detach this surface before Trim can close its previous sheet.
            _ahead = null;
            if (last is not null)
            {
                if (last.Sheet < cell.Sheet && cell.Sheet < source.Cell(long.MaxValue).Sheet) _ahead = cell.Sheet + 1;
                if (last.Sheet > cell.Sheet && cell.Sheet > 0) _ahead = cell.Sheet - 1;
            }
            Trim();
        }
        if (_ready.TryGetValue(cell.Sheet, out var sheet)) Display(view, cell, sheet);
        else view.Blank();
        Pump();
    }

    internal void Hide(PreviewThumb view)
    {
        if (!_wanted.Remove(view)) return;
        view.Blank();
        if (_wanted.Count == 0) _ahead = null;
        Trim();
        Pump();
    }

    private bool Visible(uint id)
    {
        foreach (var cell in _wanted.Values) if (id == cell.Sheet) return true;
        return false;
    }

    private void Trim()
    {
        foreach (var id in _waiting.Keys) if (!Visible(id)) _waiting.Remove(id);
        if (_waiting.Count != 0) _ahead = null;
        foreach (var (id, sheet) in _ready)
        {
            if (id == _ahead || Visible(id)) continue;
            _ready.Remove(id);
            Account(-(long)sheet.Width * sheet.Height);
            sheet.Image.Dispose();
        }
    }

    internal void Clear()
    {
        foreach (var view in _wanted.Keys) view.Blank();
        _wanted.Clear();
        _ahead = null;
        Trim();
    }

    // Do not queue a Task per pointer event behind a slow server. When a slot
    // opens, find the newest missing sheet, skipping all superseded positions.
    private void Pump()
    {
        if (_gone || _reading.Count >= 2) return;
        bool missing = false;
        foreach (var cell in _wanted.Values)
        {
            if (_ready.ContainsKey(cell.Sheet)) continue;
            missing = true;
            if (_reading.Contains(cell.Sheet)) continue;
            if (_waiting.TryGetValue(cell.Sheet, out var cost) && cost + Pixels > Budget) continue;
            _waiting.Remove(cell.Sheet);
            _reading.Add(cell.Sheet);
            _ = Decode(cell.Sheet);
            return;
        }
        if (!missing && _ahead is { } id && !_ready.ContainsKey(id) && _reading.Add(id)) _ = Decode(id);
    }

    private async Task Decode(uint id)
    {
        ulong reserved = 0;
        SoftwareBitmapSource? image = null;
        SoftwareBitmap? bitmap = null;
        bool Current() => !_gone && (Visible(id) || id == _ahead);
        try
        {
            var bytes = await source.Sheet(id);
            if (!Current() || bytes.Length is 0 or > PosterCache.MaxBytes) return;
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var (width, height) = (decoder.PixelWidth, decoder.PixelHeight);
            var cost = (ulong)width * height;
            if (!Current() || cost is 0 or > MaxPixels || cost > Budget || width > 16384 || height > 16384) return;
            if (UnderPressure()) { Clear(); return; }
            if (cost + Pixels > Budget && Visible(id)) { _ahead = null; Trim(); }
            if (cost + Pixels > Budget)
            {
                if (Visible(id)) _waiting[id] = cost;
                return;
            }
            reserved = cost;
            Account((long)cost);
#if DEBUG
            if (BeforeDecode is { } wait) await wait(id);
#endif
            bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            if (!Current()) return;
            image = new SoftwareBitmapSource();
            var upload = image.SetBitmapAsync(bitmap);
            bitmap = null; // The source now owns the pixels, including on device loss.
            await upload;
            if (!Current()) return;
            var sheet = new Sheet(image, width, height);
            _ready.Add(id, sheet);
            image = null;
            reserved = 0;
            foreach (var (view, cell) in _wanted)
                if (cell.Sheet == id) Display(view, cell, sheet);
        }
        catch (OutOfMemoryException)
        {
            // Optional thumbnails must not take the player down under native decoder pressure.
            _retryAfter = Environment.TickCount64 + 30000;
            Clear();
        }
        catch (Exception e) { MpvTrace.Write($"preview: {e.GetType().Name}"); }
        finally
        {
            image?.Dispose();
            bitmap?.Dispose();
            Account(-(long)reserved);
            _reading.Remove(id);
            if (!_ready.ContainsKey(id) && !_waiting.ContainsKey(id))
            {
                if (id == _ahead) _ahead = null;
                // A failure must not turn into a hot retry loop. Retry only on a new gesture.
                foreach (var (view, cell) in _wanted)
                    if (cell.Sheet == id) { _wanted.Remove(view); view.Blank(); }
            }
            Pump();
        }
    }

    private static void Display(PreviewThumb view, PreviewCell cell, Sheet sheet)
    {
        if (cell.Width == 0) cell = cell with { Width = sheet.Width, Height = sheet.Height };
        // The last sheet may be shorter than the others.
        if (cell.Height == 0 || (ulong)cell.X + cell.Width > sheet.Width || (ulong)cell.Y + cell.Height > sheet.Height ||
            cell.Height > 3UL * cell.Width) { view.Blank(); return; }
        view.Display(sheet.Image, sheet.Width, sheet.Height, cell);
    }

    public void Dispose()
    {
        if (_gone) return;
        _gone = true;
        Clear();
        (source as IDisposable)?.Dispose();
    }
}

/// <summary>One frame in a thin light border.</summary>
internal sealed class PreviewThumb : Grid
{
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly Canvas _window = new();
    private PlayerPreview? _source;

    public PreviewThumb(double width)
    {
        Width = width;
        Height = width * 9 / 16;
        CornerRadius = new CornerRadius(6);
        Background = PlayerUi.Brush(PlayerUi.Ink);
        BorderBrush = PlayerUi.Brush(0x66FFFFFF);
        BorderThickness = new Thickness(2);
        Visibility = Visibility.Collapsed;
        _window.Children.Add(_image);
        Children.Add(_window);
    }

    /// <summary>Where the frames come from; null hides it.</summary>
    public PlayerPreview? Source
    {
        get => _source;
        set
        {
            Hide();
            _source = value;
        }
    }

    public void Hide()
    {
        _source?.Hide(this);
        Blank();
    }

    internal void Blank()
    {
        _image.Source = null;
        Visibility = Visibility.Collapsed;
    }

    public void Show(double seconds) => _source?.Show(this, seconds);

    internal void Display(SoftwareBitmapSource sheet, uint width, uint height, PreviewCell cell)
    {
        Visibility = Visibility.Visible;
        var inner = Width - 4;
        var k = inner / cell.Width;
        var tall = cell.Height * k;
        Height = tall + 4;
        _window.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, inner, tall) };
        _image.Width = width * k;
        _image.Height = height * k;
        Canvas.SetLeft(_image, -(double)cell.X * k);
        Canvas.SetTop(_image, -(double)cell.Y * k);
        if (!ReferenceEquals(_image.Source, sheet)) _image.Source = sheet;
    }
}
#endif
