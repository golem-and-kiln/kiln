using Avalonia.Controls;
using DecompObserver.Models;

namespace DecompObserver.Views;

public partial class N64PlatformView : UserControl, ICanvasHost
{
    public KfCanvasView CanvasView => Canvas;

    public N64PlatformView(Action<string, GameCanvasSnapshot> _)
    {
        InitializeComponent();
    }

    public N64PlatformView() : this((_, _) => { }) { }

    public void Bind(GameCanvasSnapshot snapshot) => Canvas.Bind(snapshot);
}
