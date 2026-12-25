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
    private void ShowEngineCards(string title, string subtitle, Func<Task<List<HomeTile>>> read) => Over(new TitlesPage(this, title, subtitle, read));

    private sealed class TitlesPage(ShellWindow shell, string title, string subtitle, Func<Task<List<HomeTile>>> read) : EngineListPage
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
            _body!.Children.Clear();
            _body.Children.Add(Waiting(MediaCardShape.Poster, 3));
            try
            {
                var tiles = await read();
                if (!shell.Showing(this)) return;
                _note!.Text = $"{subtitle} · {tiles.Count} 部";
                if (tiles.Count == 0)
                {
                    _body.Children.Clear();
                    _body.Children.Add(Hint(PlayerIcons.SearchOff, "没有找到", "TMDB 上没有相关的作品", 80));
                    return;
                }
                NewWall(_body, "titles", MediaCardShape.Poster).Show(tiles.Select(shell.TitleCard).ToList());
            }
            catch (Exception e) when (e is EngineException or InvalidOperationException)
            {
                if (shell.Showing(this)) Set(_body, Failure("titles", EngineTrialSession.Describe(e), () => _ = Fill()));
            }
            FocusFirst(shell._keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        }
    }

    /// <summary>A TMDB title: green when a server has it.</summary>
    private MediaCard TitleCard(HomeTile tile)
    {
        var (title, _, key) = TileText(tile);
        return new MediaCard(key, title, () => OpenEngineDetail(tile))
        {
            Subtitle = tile is HomeTile.Card { Value: var card } ? PlayerRules.PosterLine(card) : null,
            Resources = tile is HomeTile.Card { OnServer: not null } ? 1 : null, Picture = () => PosterArt(tile),
        };
    }
}
#endif
