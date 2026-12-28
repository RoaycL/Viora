#if VIORA_ENGINE
using System;
using System.Collections.Generic;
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

/// <summary>The frames of one file, ready for the screen; the last few JPEGs stay decoded.</summary>
internal sealed class PlayerPreview(Previews source) : IDisposable
{
    private readonly SemaphoreSlim _reads = new(2, 2);
    private readonly Dictionary<uint, Task<BitmapImage?>> _sheets = [];
    private readonly List<uint> _recent = [];
    private bool _gone;

    /// <summary>The picture at a time and the part of it to show; null while it can't be read. On the UI thread.</summary>
    public async Task<(BitmapImage Sheet, PreviewCell Cell)?> At(double seconds)
    {
        if (_gone) return null;
        var cell = source.Cell((long)(seconds * 1000));
        _recent.Remove(cell.Sheet);
        _recent.Add(cell.Sheet);
        if (!_sheets.TryGetValue(cell.Sheet, out var asked)) _sheets[cell.Sheet] = asked = Decode(cell.Sheet);
        // One Jellyfin image is a grid of dozens of frames. BIF entries are single frames.
        while (_recent.Count > (cell.Width == 0 ? 6 : 2))
        {
            _sheets.Remove(_recent[0]);
            _recent.RemoveAt(0);
        }
        var sheet = await asked;
        if (_gone || _sheets.GetValueOrDefault(cell.Sheet) != asked) return null;
        if (sheet is not { PixelWidth: > 0, PixelHeight: > 0 })
        {
            _sheets.Remove(cell.Sheet); // asked again next time
            return null;
        }
        if (cell.Width == 0) return (sheet, cell with { Width = (uint)sheet.PixelWidth, Height = (uint)sheet.PixelHeight });
        // The last sheet may be shorter than the others.
        return cell.Height == 0 || (long)cell.X + cell.Width > sheet.PixelWidth || (long)cell.Y + cell.Height > sheet.PixelHeight
            ? null : (sheet, cell);
    }

    private async Task<BitmapImage?> Decode(uint sheet)
    {
        await _reads.WaitAsync();
        try
        {
            if (_gone || !_recent.Contains(sheet)) return null;
            var bytes = await source.Sheet(sheet);
            if (_gone || !_recent.Contains(sheet) || bytes.Length is 0 or > PosterCache.MaxBytes) return null;
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            // Native cell coordinates cannot be used on a downsampled sheet.
            if (_gone || !_recent.Contains(sheet) || (ulong)decoder.PixelWidth * decoder.PixelHeight > 24 * 1024 * 1024) return null;
            stream.Seek(0);
            var image = new BitmapImage { AutoPlay = false };
            await image.SetSourceAsync(stream);
            return image;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            MpvTrace.Write($"preview: {e.GetType().Name}");
            return null;
        }
        finally { _reads.Release(); }
    }

    public void Dispose()
    {
        if (_gone) return;
        _gone = true;
        _sheets.Clear();
        _recent.Clear();
        source.Dispose();
    }
}

/// <summary>One frame in a thin light border. The last one stays until the next is ready, so dragging doesn't flicker.</summary>
internal sealed class PreviewThumb : Grid
{
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly Canvas _window = new();
    private PlayerPreview? _source;
    private int _asked;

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
            _source = value;
            _asked++;
            _image.Source = null;
            Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public async void Show(double seconds)
    {
        if (_source is not { } source) return;
        var turn = ++_asked;
        var found = await source.At(seconds);
        if (turn != _asked || found is not { } frame) return;
        var (sheet, cell) = frame;
        var inner = Width - 4;
        var k = inner / cell.Width;
        var tall = cell.Height * k;
        Height = tall + 4;
        _window.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, inner, tall) };
        _image.Width = sheet.PixelWidth * k;
        _image.Height = sheet.PixelHeight * k;
        Canvas.SetLeft(_image, -(double)cell.X * k);
        Canvas.SetTop(_image, -(double)cell.Y * k);
        if (!ReferenceEquals(_image.Source, sheet)) _image.Source = sheet;
    }
}
#endif
