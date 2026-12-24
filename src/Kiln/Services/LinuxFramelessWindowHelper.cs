using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace DecompObserver.Services;

public static class LinuxFramelessWindowHelper
{
    public static void Apply(Window window, Panel rootOverlayHost, Border? outerBorder = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        window.SystemDecorations = SystemDecorations.None;
        window.ExtendClientAreaToDecorationsHint = false;

        CornerRadius normalRadius = outerBorder?.CornerRadius ?? default;
        Thickness normalThickness = outerBorder?.BorderThickness ?? default;

        var gripLayer = new Panel
        {
            ZIndex = 1000,
            IsHitTestVisible = true,
            Background = null
        };

        const double edgeThickness = 5;
        const double cornerSize = 8;

        Border CreateGrip(
            WindowEdge edge,
            StandardCursorType cursor,
            HorizontalAlignment hAlign,
            VerticalAlignment vAlign,
            double width,
            double height,
            Thickness margin)
        {
            var grip = new Border
            {
                Background = Brushes.Transparent,
                Cursor = new Cursor(cursor),
                HorizontalAlignment = hAlign,
                VerticalAlignment = vAlign,
                Margin = margin
            };
            if (!double.IsNaN(width)) grip.Width = width;
            if (!double.IsNaN(height)) grip.Height = height;

            grip.PointerPressed += (_, e) =>
            {
                if (window.CanResize
                    && window.WindowState == WindowState.Normal
                    && e.GetCurrentPoint(window).Properties.IsLeftButtonPressed)
                {
                    window.BeginResizeDrag(edge, e);
                    e.Handled = true;
                }
            };
            return grip;
        }

        gripLayer.Children.Add(CreateGrip(
            WindowEdge.North, StandardCursorType.SizeNorthSouth,
            HorizontalAlignment.Stretch, VerticalAlignment.Top,
            double.NaN, edgeThickness, new Thickness(cornerSize, 0, cornerSize, 0)));
        gripLayer.Children.Add(CreateGrip(
            WindowEdge.South, StandardCursorType.SizeNorthSouth,
            HorizontalAlignment.Stretch, VerticalAlignment.Bottom,
            double.NaN, edgeThickness, new Thickness(cornerSize, 0, cornerSize, 0)));
        gripLayer.Children.Add(CreateGrip(
            WindowEdge.West, StandardCursorType.SizeWestEast,
            HorizontalAlignment.Left, VerticalAlignment.Stretch,
            edgeThickness, double.NaN, new Thickness(0, cornerSize, 0, cornerSize)));
        gripLayer.Children.Add(CreateGrip(
            WindowEdge.East, StandardCursorType.SizeWestEast,
            HorizontalAlignment.Right, VerticalAlignment.Stretch,
            edgeThickness, double.NaN, new Thickness(0, cornerSize, 0, cornerSize)));

        gripLayer.Children.Add(CreateGrip(
            WindowEdge.NorthWest, StandardCursorType.TopLeftCorner,
            HorizontalAlignment.Left, VerticalAlignment.Top,
            cornerSize, cornerSize, default));
        gripLayer.Children.Add(CreateGrip(
            WindowEdge.NorthEast, StandardCursorType.TopRightCorner,
            HorizontalAlignment.Right, VerticalAlignment.Top,
            cornerSize, cornerSize, default));
        gripLayer.Children.Add(CreateGrip(
            WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner,
            HorizontalAlignment.Left, VerticalAlignment.Bottom,
            cornerSize, cornerSize, default));
        gripLayer.Children.Add(CreateGrip(
            WindowEdge.SouthEast, StandardCursorType.BottomRightCorner,
            HorizontalAlignment.Right, VerticalAlignment.Bottom,
            cornerSize, cornerSize, default));

        rootOverlayHost.Children.Add(gripLayer);

        void SyncChromeState()
        {
            bool normal = window.WindowState == WindowState.Normal;
            gripLayer.IsVisible = normal && window.CanResize;
            if (outerBorder is not null)
            {
                outerBorder.CornerRadius = normal ? normalRadius : new CornerRadius(0);
                outerBorder.BorderThickness = normal ? normalThickness : new Thickness(0);
            }
        }

        SyncChromeState();
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty || e.Property == Window.CanResizeProperty)
            {
                SyncChromeState();
            }
        };
    }
}
