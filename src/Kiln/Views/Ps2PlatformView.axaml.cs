using Avalonia.Controls;
using DecompObserver.Models;

namespace DecompObserver.Views;

public partial class Ps2PlatformView : UserControl, ICanvasHost
{
    public KfCanvasView CanvasView => Canvas;

    public Ps2PlatformView(Action<string, GameCanvasSnapshot> _)
    {
        InitializeComponent();
    }

    public Ps2PlatformView() : this((_, _) => { }) { }

    public void Bind(GameCanvasSnapshot snapshot) => Canvas.Bind(snapshot);
}
