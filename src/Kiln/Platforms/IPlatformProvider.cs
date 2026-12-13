using Avalonia.Controls;
using DecompObserver.Models;

namespace DecompObserver.Platforms;

public interface IPlatformProvider
{
    string Id { get; }
    string DisplayName { get; }
    string ShortBadge { get; }
    string AccentHex { get; }

    IReadOnlyList<GameCanvasSnapshot> ScanGames(string hubRoot);
    GameCanvasSnapshot ScanGameDirectory(string title, string gameDir, ProjectSlotMap? slotOverrides = null);
    Control CreatePlatformView(Action<string, GameCanvasSnapshot> onAction);
    void BindSnapshot(Control view, GameCanvasSnapshot snapshot);
}
