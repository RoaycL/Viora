#if VIORA_ENGINE
using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI.Mpv;

internal sealed partial class MpvPlayerPage
{
    private SubtitleTranslator? _translator;
    private string? TranslationText { get; set; }

    private void TranslationMenu(PlayerControlPanel panel)
    {
        if (_translator is { } active)
            panel.Toggle("本机 AI 翻译", $"翻译为{active.Target} · 关闭后恢复原副字幕", true, () =>
            {
                StopTranslation();
                panel.Refresh();
            });
        else
            panel.Link("本机 AI 翻译", "设置并开启", button =>
            {
                _menu.CloseAll();
                _ = OpenTranslation();
            });
    }

    private async Task OpenTranslation()
    {
        if (_dialog || _closed || !_loaded || _switching || !IsLoaded || _mpv is not { } mpv) return;
        var main = mpv.Subtitles.Main;
        if (mpv.Tracks().FirstOrDefault(t => t.Type == "sub" && t.Id == main) is not { IsText: true })
        {
            Toast("请先选择文字主字幕，图形字幕无法实时翻译");
            return;
        }
        var current = _stream;
        var request = _subtitleRequest;
        _dialog = true;
        try
        {
            var port = new TextBox { Header = "本机服务端口", Text = _engine.LocalText("translation.port") is { Length: > 0 } saved ? saved : "11434", MaxLength = 5 };
            var model = new TextBox { Header = "模型名称", Text = _engine.LocalText("translation.model"), PlaceholderText = "填写已在本机加载的模型名", MaxLength = 128 };
            string[] languages = ["简体中文", "繁體中文", "英语", "日语", "韩语"];
            var language = new ComboBox { Header = "翻译为", ItemsSource = languages, SelectedIndex = Math.Max(0, Array.IndexOf(languages, _engine.LocalText("translation.target"))) };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            var dialog = PlayerUi.Dress(new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ElementTheme.Dark, Title = "本机 AI 翻译",
                PrimaryButtonText = "本次播放开启", CloseButtonText = "取消",
                Content = new StackPanel
                {
                    Spacing = 12, MaxWidth = 420,
                    Children =
                    {
                        new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "需要本机运行兼容 /v1/chat/completions 的模型服务。开启后将当前主字幕逐句发送到 127.0.0.1，译文显示在副字幕位置。切集或换轨后关闭。" },
                        port, model, language, error,
                    },
                },
            });
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (int.TryParse(port.Text, out var n) && n is >= 1 and <= 65535 &&
                    !string.IsNullOrWhiteSpace(model.Text) && language.SelectedIndex >= 0) return;
                error.Text = "请填写 1 至 65535 之间的端口和模型名称，并选择目标语言";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            };
            ShowPointer(true);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed || !IsLoaded ||
                !_loaded || _switching || request != _subtitleRequest ||
                !ReferenceEquals(mpv, _mpv) || !ReferenceEquals(current, _stream) || main != mpv.Subtitles.Main) return;
            var target = languages[language.SelectedIndex];
            var translator = new SubtitleTranslator(int.Parse(port.Text), model.Text, target);
            _engine.SetLocalText("translation.port", port.Text);
            _engine.SetLocalText("translation.model", model.Text.Trim());
            _engine.SetLocalText("translation.target", target);
            if (!mpv.WatchPrimaryText(true)) { Toast("当前播放内核无法读取主字幕"); return; }
            _subtitleRequest++;
            _translator = translator;
            TranslationText = "";
            PlaceSubtitles();
            Toast($"已开启本机翻译 · {target}");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            StopTranslation();
            AppLog.Write($"operation=subtitle_translation stage=open outcome=failed errorCode={e.GetType().Name}");
            if (!_closed && IsLoaded) Toast("无法开启翻译，请检查本机服务设置");
        }
        finally { _dialog = false; if (!_closed && IsLoaded) Focus(FocusState.Programmatic); }
    }

    private async Task TranslateLine(string text)
    {
        if (_translator is not { } active) return;
        try
        {
            TranslationText = "";
            PlaceSubtitles();
            var translated = await active.Translate(text);
            if (translated is null || !ReferenceEquals(active, _translator) || _closed) return;
            TranslationText = translated;
            PlaceSubtitles();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (!ReferenceEquals(active, _translator) || _closed) return;
            StopTranslation();
            _menu.RefreshPanel(SubtitlePanel);
            AppLog.Write($"operation=subtitle_translation stage=request outcome=failed errorCode={e.GetType().Name}");
            Toast(e is HttpRequestException or TaskCanceledException
                ? "本机翻译服务不可用，请检查端口和模型名称" : "翻译服务返回异常，已恢复原字幕", 5);
        }
    }

    private void StopTranslation()
    {
        if (_translator is null) return;
        _translator.Clear();
        _translator = null;
        TranslationText = null;
        _mpv?.WatchPrimaryText(false);
        if (!_closed) PlaceSubtitles();
    }
}
#endif
