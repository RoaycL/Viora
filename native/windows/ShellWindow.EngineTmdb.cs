#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// A person's work or a network's shows, as a poster wall.
internal sealed partial class ShellWindow
{
    /// <summary>TMDB titles as a poster wall over the current page; Esc comes back.</summary>
    private void ShowEngineCards(string title, string subtitle, Func<Task<TmdbCard[]>> read) => Over(new TitlesPage(this, title, subtitle, read));

    private sealed class TitlesPage(ShellWindow shell, string title, string subtitle, Func<Task<TmdbCard[]>> read) : EngineListPage
    {
        private StackPanel? _body;
        private TextBlock? _note;

        public override void Start()
        {
            (var head, _note) = Header(title, subtitle, 20, 24);
            Column.Children.Add(head);
            _body = Section("titles", 12);
            _ = Fill();
        }

        private async Task Fill()
        {
            RemoveRow("titles", _body!);
            _body!.Children.Add(Waiting(MediaCardShape.Poster, 3));
            try
            {
                var titles = await read();
                if (shell._exiting || !shell.Showing(this)) return;
                _note!.Text = $"{subtitle} · {titles.Length} 部";
                if (titles.Length == 0)
                {
                    _body.Children.Clear();
                    _body.Children.Add(Hint(PlayerIcons.SearchOff, "没有找到", "TMDB 上没有相关的作品", 80));
                    return;
                }
                NewWall(_body, "titles", MediaCardShape.Poster).Show(titles.Select(shell.TitleCard).ToList());
            }
            catch (Exception e) when (e is EngineException or InvalidOperationException)
            {
                if (shell._exiting || !shell.Showing(this)) return;
                Set(_body, Failure("titles", EngineTrialSession.Describe(e), () => _ = Fill()));
            }
            if (shell.TopRows == this) FocusFirst(shell._keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        }
    }
}
#endif
