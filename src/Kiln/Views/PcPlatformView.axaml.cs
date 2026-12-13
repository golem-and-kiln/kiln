using Avalonia.Controls;
using DecompObserver.Models;

namespace DecompObserver.Views;

public partial class PcPlatformView : UserControl, ICanvasHost
{
    public KfCanvasView CanvasView => Canvas;

    public PcPlatformView()
    {
        InitializeComponent();
    }

    public void Bind(GameCanvasSnapshot snapshot) => Canvas.Bind(snapshot);
}
