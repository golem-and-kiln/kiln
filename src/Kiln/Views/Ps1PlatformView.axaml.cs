using Avalonia.Controls;
using DecompObserver.Models;

namespace DecompObserver.Views;

public partial class Ps1PlatformView : UserControl, ICanvasHost
{
    public KfCanvasView CanvasView => Canvas;

    public Ps1PlatformView(Action<string, GameCanvasSnapshot> _)
    {
        InitializeComponent();
    }

    public Ps1PlatformView() : this((_, _) => { }) { }

    public void Bind(GameCanvasSnapshot snapshot) => Canvas.Bind(snapshot);
}
