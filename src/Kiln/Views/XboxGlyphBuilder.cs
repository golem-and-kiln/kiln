using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace DecompObserver.Views;

public enum ControllerGlyphStyle
{
    Xbox,
    PlayStation
}

/// <summary>
/// Builds crisp vector Xbox / PlayStation controller and keyboard/mouse input badges for binding buttons.
/// </summary>
internal static class XboxGlyphBuilder
{
    public static Control BuildControllerBadge(string binding, ControllerGlyphStyle style = ControllerGlyphStyle.Xbox)
    {
        string raw = (binding ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("Unbound", StringComparison.OrdinalIgnoreCase))
        {
            return new TextBlock
            {
                Text = "—",
                FontSize = 12,
                Foreground = Brush("#64748B"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        string norm = raw.ToUpperInvariant();
        string faceKey = norm switch
        {
            "CROSS" => "A",
            "CIRCLE" => "B",
            "SQUARE" => "X",
            "TRIANGLE" => "Y",
            _ => norm
        };

        if (faceKey is "A" or "B" or "X" or "Y")
        {
            if (style == ControllerGlyphStyle.PlayStation)
            {
                return BuildPlayStationFaceGlyph(faceKey);
            }

            (string fill, string stroke, string fg) = faceKey switch
            {
                "A" => ("#15803D", "#22C55E", "#F0FDF4"),
                "B" => ("#991B1B", "#EF4444", "#FEF2F2"),
                "X" => ("#1E40AF", "#3B82F6", "#EFF6FF"),
                _ => ("#92400E", "#F59E0B", "#FFFBEB")
            };
            return new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(999),
                Background = Brush(fill),
                BorderBrush = Brush(stroke),
                BorderThickness = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new CenteredGlyphText(faceKey, 12, FontWeight.ExtraBold, Brush(fg))
            };
        }

        if (norm is "LB" or "RB" or "L1" or "R1")
        {
            bool isRight = norm is "RB" or "R1";
            string text = style == ControllerGlyphStyle.PlayStation
                ? (isRight ? "R1" : "L1")
                : (isRight ? "RB" : "LB");
            return new Border
            {
                Width = 36,
                Height = 22,
                CornerRadius = new CornerRadius(9, 9, 3, 3),
                Background = Brush("#1E293B"),
                BorderBrush = Brush("#64748B"),
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new CenteredGlyphText(text, 10.5, FontWeight.ExtraBold, Brush("#F8FAFC"))
            };
        }

        if (norm is "LT" or "RT" or "L2" or "R2")
        {
            bool isRight = norm is "RT" or "R2";
            string text = style == ControllerGlyphStyle.PlayStation
                ? (isRight ? "R2" : "L2")
                : (isRight ? "RT" : "LT");
            return new Border
            {
                Width = 36,
                Height = 22,
                CornerRadius = new CornerRadius(4, 4, 9, 9),
                Background = Brush("#1E293B"),
                BorderBrush = Brush("#38BDF8"),
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new CenteredGlyphText(text, 10.5, FontWeight.ExtraBold, Brush("#BAE6FD"))
            };
        }

        if (norm is "START" or "MENU" or "OPTIONS")
        {
            return style == ControllerGlyphStyle.PlayStation
                ? BuildPlayStationOptionsGlyph()
                : BuildXboxMenuGlyph();
        }

        if (norm is "BACK / VIEW" or "BACK" or "VIEW" or "SELECT" or "SHARE" or "CREATE" or "TOUCHPAD")
        {
            return style == ControllerGlyphStyle.PlayStation
                ? BuildPlayStationCreateGlyph()
                : BuildXboxViewGlyph();
        }

        if (norm.StartsWith("D-PAD", StringComparison.Ordinal) || norm.StartsWith("DPAD", StringComparison.Ordinal))
        {
            string dir = norm.StartsWith("D-PAD", StringComparison.Ordinal)
                ? (norm.Length > 5 ? norm[5..].Trim() : "")
                : (norm.Length > 4 ? norm[4..].Trim() : "");
            return style == ControllerGlyphStyle.PlayStation
                ? BuildPlayStationDpadGlyph(dir)
                : BuildDpadGlyph(dir);
        }

        if (norm.StartsWith("LEFT STICK", StringComparison.Ordinal)
            || norm.StartsWith("RIGHT STICK", StringComparison.Ordinal)
            || norm is "LS CLICK" or "RS CLICK" or "L3" or "R3" or "L3 CLICK" or "R3 CLICK")
        {
            bool isRight = norm.StartsWith("RIGHT", StringComparison.Ordinal)
                || norm.StartsWith("RS", StringComparison.Ordinal)
                || norm.StartsWith("R3", StringComparison.Ordinal);
            bool isClick = norm.EndsWith("CLICK", StringComparison.Ordinal) || norm is "L3" or "R3";
            string dir = "";
            if (!isClick)
            {
                int idx = norm.IndexOf("STICK", StringComparison.Ordinal);
                if (idx >= 0) dir = norm[(idx + 5)..].Trim();
            }

            string circleText = isClick && style == ControllerGlyphStyle.PlayStation
                ? (isRight ? "R3" : "L3")
                : (isRight ? "R" : "L");

            Control stick = BuildStickGlyph(circleText, isClick, dir);
            return isClick
                ? WrapWithLabel(stick, "Click", "#E2E8F0")
                : stick;
        }

        return new TextBlock
        {
            Text = raw,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush("#E2E8F0"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static Control BuildKbmBadge(string binding)
    {
        string raw = (binding ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("Unbound", StringComparison.OrdinalIgnoreCase))
        {
            return new TextBlock
            {
                Text = "—",
                FontSize = 12,
                Foreground = Brush("#64748B"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        if (raw.StartsWith("Mouse", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("Scroll", StringComparison.OrdinalIgnoreCase))
        {
            var mouseGlyph = BuildMouseGlyph(raw);
            string label = raw switch
            {
                "Mouse Left" => "LMB",
                "Mouse Right" => "RMB",
                "Mouse Middle" => "MMB",
                "Mouse Move" => "Mouse",
                "Mouse 4" => "Mouse 4",
                "Mouse 5" => "Mouse 5",
                "Scroll Up" => "Wheel ↑",
                "Scroll Down" => "Wheel ↓",
                _ => raw
            };
            return WrapWithLabel(mouseGlyph, label, "#E2E8F0");
        }

        return new Border
        {
            MinWidth = 26,
            Height = 22,
            CornerRadius = new CornerRadius(4),
            Background = Brush("#1B202E"),
            BorderBrush = Brush("#475569"),
            BorderThickness = new Thickness(1, 1, 1, 2),
            Padding = new Thickness(8, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new CenteredGlyphText(raw, 11, FontWeight.Bold, Brush("#F8FAFC"))
        };
    }

    private static Control BuildPlayStationFaceGlyph(string faceKey)
    {
        Control symbol = faceKey switch
        {
            "A" => new PathShape
            {
                Width = 10,
                Height = 10,
                Data = Geometry.Parse("M 1,1 L 9,9 M 9,1 L 1,9"),
                Stroke = Brush("#60A5FA"),
                StrokeThickness = 2.0,
                StrokeLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            "B" => new Ellipse
            {
                Width = 10.5,
                Height = 10.5,
                Stroke = Brush("#F87171"),
                StrokeThickness = 2.0,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            "X" => new Rectangle
            {
                Width = 9.5,
                Height = 9.5,
                Stroke = Brush("#F472B6"),
                StrokeThickness = 2.0,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            _ => new PathShape
            {
                Width = 11,
                Height = 10,
                Data = Geometry.Parse("M 5.5,0.8 L 10.2,9.2 H 0.8 Z"),
                Stroke = Brush("#34D399"),
                StrokeThickness = 1.9,
                StrokeJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        return new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(999),
            Background = Brush("#1E293B"),
            BorderBrush = Brush("#475569"),
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = symbol
        };
    }

    private static Control BuildXboxMenuGlyph()
    {
        var canvas = new Canvas
        {
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        canvas.Children.Add(new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(999),
            Background = Brush("#1E293B"),
            BorderBrush = Brush("#64748B"),
            BorderThickness = new Thickness(1.4)
        });
        canvas.Children.Add(new PathShape
        {
            Data = Geometry.Parse("M 6.5,7.5 H 15.5 M 6.5,11 H 15.5 M 6.5,14.5 H 15.5"),
            Stroke = Brush("#F8FAFC"),
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round
        });
        return canvas;
    }

    private static Control BuildXboxViewGlyph()
    {
        var canvas = new Canvas
        {
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        canvas.Children.Add(new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(999),
            Background = Brush("#1E293B"),
            BorderBrush = Brush("#64748B"),
            BorderThickness = new Thickness(1.4)
        });
        canvas.Children.Add(new PathShape
        {
            Data = Geometry.Parse("M 6.5,6.5 H 12 V 12 H 6.5 Z M 10,10 H 15.5 V 15.5 H 10 Z"),
            Stroke = Brush("#F8FAFC"),
            StrokeThickness = 1.35,
            StrokeJoin = PenLineJoin.Round
        });
        return canvas;
    }

    private static Control BuildPlayStationOptionsGlyph()
    {
        var canvas = new Canvas
        {
            Width = 14,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        canvas.Children.Add(new Border
        {
            Width = 14,
            Height = 22,
            CornerRadius = new CornerRadius(7),
            Background = Brush("#1E293B"),
            BorderBrush = Brush("#64748B"),
            BorderThickness = new Thickness(1.4)
        });
        canvas.Children.Add(new PathShape
        {
            Data = Geometry.Parse("M 4,7.5 H 10 M 4,11 H 10 M 4,14.5 H 10"),
            Stroke = Brush("#F8FAFC"),
            StrokeThickness = 1.4,
            StrokeLineCap = PenLineCap.Round
        });
        return canvas;
    }

    private static Control BuildPlayStationCreateGlyph()
    {
        var canvas = new Canvas
        {
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        canvas.Children.Add(new PathShape
        {
            Data = Geometry.Parse("M 5,8 L 3.2,4 M 11,6.5 V 2 M 17,8 L 18.8,4"),
            Stroke = Brush("#94A3B8"),
            StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round
        });
        var pill = new Border
        {
            Width = 12,
            Height = 11,
            CornerRadius = new CornerRadius(4),
            Background = Brush("#1E293B"),
            BorderBrush = Brush("#64748B"),
            BorderThickness = new Thickness(1.4)
        };
        Canvas.SetLeft(pill, 5);
        Canvas.SetTop(pill, 9);
        canvas.Children.Add(pill);
        return canvas;
    }

    private static Control BuildStickGlyph(string text, bool isClick, string dir)
    {
        double fontSize = text.Length > 1 ? 9.5 : 11.0;

        if (string.IsNullOrEmpty(dir))
        {
            return new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(999),
                Background = Brush("#1E293B"),
                BorderBrush = Brush(isClick ? "#38BDF8" : "#64748B"),
                BorderThickness = new Thickness(isClick ? 2.0 : 1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new CenteredGlyphText(text, fontSize, FontWeight.ExtraBold, Brush("#F8FAFC"))
            };
        }

        (double cw, double ch, double left, double top, string triData) = dir switch
        {
            "UP" => (22.0, 26.0, 1.0, 5.0, "M 11,0 L 15,4 H 7 Z"),
            "DOWN" => (22.0, 26.0, 1.0, 1.0, "M 11,26 L 15,22 H 7 Z"),
            "LEFT" => (26.0, 22.0, 5.0, 1.0, "M 0,11 L 4,7 V 15 Z"),
            "RIGHT" => (26.0, 22.0, 1.0, 1.0, "M 26,11 L 22,7 V 15 Z"),
            _ => (22.0, 22.0, 1.0, 1.0, "")
        };

        var canvas = new Canvas
        {
            Width = cw,
            Height = ch,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var circle = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(999),
            Background = Brush("#1E293B"),
            BorderBrush = Brush(isClick ? "#38BDF8" : "#64748B"),
            BorderThickness = new Thickness(isClick ? 1.8 : 1.5),
            Child = new CenteredGlyphText(text, text.Length > 1 ? 8.8 : 10.5, FontWeight.ExtraBold, Brush("#F8FAFC"))
        };
        Canvas.SetLeft(circle, left);
        Canvas.SetTop(circle, top);
        canvas.Children.Add(circle);

        if (!string.IsNullOrEmpty(triData))
        {
            canvas.Children.Add(new PathShape
            {
                Data = Geometry.Parse(triData),
                Fill = Brush("#38BDF8")
            });
        }
        return canvas;
    }

    private static Control BuildDpadGlyph(string dir)
    {
        var canvas = new Canvas
        {
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        canvas.Children.Add(new PathShape
        {
            Data = Geometry.Parse("M 8,1 H 14 V 8 H 21 V 14 H 14 V 21 H 8 V 14 H 1 V 8 H 8 Z"),
            Fill = Brush("#1E293B"),
            Stroke = Brush("#64748B"),
            StrokeThickness = 1.3,
            StrokeJoin = PenLineJoin.Round
        });

        string? highlight = dir switch
        {
            "UP" => "M 9,2 H 13 V 8.5 H 9 Z",
            "DOWN" => "M 9,13.5 H 13 V 20 H 9 Z",
            "LEFT" => "M 2,9 H 8.5 V 13 H 2 Z",
            "RIGHT" => "M 13.5,9 H 20 V 13 H 13.5 Z",
            _ => null
        };
        if (highlight is not null)
        {
            canvas.Children.Add(new PathShape
            {
                Data = Geometry.Parse(highlight),
                Fill = Brush("#38BDF8")
            });
        }
        return canvas;
    }

    private static Control BuildPlayStationDpadGlyph(string dir)
    {
        var canvas = new Canvas
        {
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        void AddArm(string pathData, bool active)
        {
            canvas.Children.Add(new PathShape
            {
                Data = Geometry.Parse(pathData),
                Fill = Brush(active ? "#38BDF8" : "#1E293B"),
                Stroke = Brush(active ? "#7DD3FC" : "#64748B"),
                StrokeThickness = 1.15,
                StrokeJoin = PenLineJoin.Round
            });
        }

        AddArm("M 8.2,1.5 H 13.8 V 6.8 L 11,9.3 L 8.2,6.8 Z", dir == "UP");
        AddArm("M 8.2,15.2 L 11,12.7 L 13.8,15.2 V 20.5 H 8.2 Z", dir == "DOWN");
        AddArm("M 1.5,8.2 H 6.8 L 9.3,11 L 6.8,13.8 H 1.5 Z", dir == "LEFT");
        AddArm("M 15.2,8.2 H 20.5 V 13.8 H 15.2 L 12.7,11 Z", dir == "RIGHT");
        return canvas;
    }

    private static Control BuildMouseGlyph(string raw)
    {
        var canvas = new Canvas { Width = 16, Height = 20, VerticalAlignment = VerticalAlignment.Center };
        canvas.Children.Add(new Border
        {
            Width = 14,
            Height = 18,
            CornerRadius = new CornerRadius(7),
            Background = Brush("#1B202E"),
            BorderBrush = Brush("#64748B"),
            BorderThickness = new Thickness(1.2)
        });
        Canvas.SetLeft(canvas.Children[0], 1);
        Canvas.SetTop(canvas.Children[0], 1);

        string norm = raw.ToUpperInvariant();
        if (norm == "MOUSE LEFT")
        {
            var lmb = new Border
            {
                Width = 6,
                Height = 7,
                CornerRadius = new CornerRadius(5, 0, 0, 0),
                Background = Brush("#38BDF8")
            };
            Canvas.SetLeft(lmb, 2);
            Canvas.SetTop(lmb, 2);
            canvas.Children.Add(lmb);
        }
        else if (norm == "MOUSE RIGHT")
        {
            var rmb = new Border
            {
                Width = 6,
                Height = 7,
                CornerRadius = new CornerRadius(0, 5, 0, 0),
                Background = Brush("#38BDF8")
            };
            Canvas.SetLeft(rmb, 8);
            Canvas.SetTop(rmb, 2);
            canvas.Children.Add(rmb);
        }
        else if (norm is "MOUSE MIDDLE" or "SCROLL UP" or "SCROLL DOWN")
        {
            var wheel = new Border
            {
                Width = 3,
                Height = 5,
                CornerRadius = new CornerRadius(1.5),
                Background = Brush("#38BDF8")
            };
            Canvas.SetLeft(wheel, 6.5);
            Canvas.SetTop(wheel, 4);
            canvas.Children.Add(wheel);
        }
        else if (norm == "MOUSE MOVE")
        {
            canvas.Children.Add(new PathShape
            {
                Data = Geometry.Parse("M 4,13 L 12,13 M 8,9 L 8,17"),
                Stroke = Brush("#38BDF8"),
                StrokeThickness = 1.3,
                StrokeLineCap = PenLineCap.Round
            });
        }
        else
        {
            canvas.Children.Add(new PathShape
            {
                Data = Geometry.Parse("M 2,9 H 14 M 8,2 V 9"),
                Stroke = Brush("#64748B"),
                StrokeThickness = 1
            });
        }

        return canvas;
    }

    private static StackPanel WrapWithLabel(Control glyph, string label, string fgHex) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 7,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            glyph,
            new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(fgHex),
                VerticalAlignment = VerticalAlignment.Center
            }
        }
    };

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));

    /// <summary>
    /// Centers glyph text by its actual ink bounding box rather than font ascender/descender metrics.
    /// </summary>
    private sealed class CenteredGlyphText : Control
    {
        private readonly FormattedText _formatted;
        private readonly Geometry? _geometry;
        private readonly Rect _inkBounds;
        private readonly IBrush _foreground;

        public CenteredGlyphText(string text, double fontSize, FontWeight weight, IBrush foreground)
        {
            _foreground = foreground;
            var typeface = new Typeface(Typeface.Default.FontFamily, FontStyle.Normal, weight);
            _formatted = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                foreground);
            _geometry = _formatted.BuildGeometry(new Point(0, 0));
            _inkBounds = _geometry?.Bounds ?? default;

            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            IsHitTestVisible = false;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double w = _inkBounds.Width > 0 ? _inkBounds.Width : _formatted.Width;
            double h = _inkBounds.Height > 0 ? _inkBounds.Height : _formatted.Height;
            return new Size(Math.Ceiling(w), Math.Ceiling(h));
        }

        public override void Render(DrawingContext context)
        {
            if (_geometry is not null && _inkBounds.Width > 0 && _inkBounds.Height > 0)
            {
                double dx = (Bounds.Width - _inkBounds.Width) / 2.0 - _inkBounds.X;
                double dy = (Bounds.Height - _inkBounds.Height) / 2.0 - _inkBounds.Y;
                using (context.PushTransform(Matrix.CreateTranslation(dx, dy)))
                {
                    context.DrawGeometry(_foreground, null, _geometry);
                }
                return;
            }

            double fx = (Bounds.Width - _formatted.Width) / 2.0;
            double fy = (Bounds.Height - _formatted.Height) / 2.0;
            context.DrawText(_formatted, new Point(fx, fy));
        }
    }
}
