using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;

namespace DecompObserver;

public partial class App : Application
{
    public static string? InitialPlatformArg { get; set; }
    public static string? InitialGameArg { get; set; }
    public static string? InitialViewArg { get; set; }
    public static string? ExplicitHubRootArg { get; set; }
    public static int? InitialStepArg { get; set; }
    public static string? RenderPngPathArg { get; set; }
    public static string? RenderPortPngPathArg { get; set; }
    public static bool SelfTestArg { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var win = new MainWindow(InitialPlatformArg, InitialGameArg, ExplicitHubRootArg);

            if (!string.IsNullOrWhiteSpace(RenderPngPathArg) || !string.IsNullOrWhiteSpace(RenderPortPngPathArg) || SelfTestArg)
            {
                win.ShowInTaskbar = false;
                win.ShowActivated = false;
                win.WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.Manual;
                win.Position = new PixelPoint(-20000, -20000);
                win.Width = 1220;
                win.Height = 740;
                win.Opened += (_, _) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        int exitCode = 0;
                        try
                        {
                            if (SelfTestArg)
                            {
                                win.RunInteractionSelfTest();
                            }
                            if (!string.IsNullOrWhiteSpace(RenderPngPathArg))
                            {
                                string outPath = Path.GetFullPath(RenderPngPathArg!);
                                win.UpdateLayout();
                                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                                using var rtb = new RenderTargetBitmap(new PixelSize(1220, 740), new Vector(96, 96));
                                rtb.Render(win);
                                rtb.Save(outPath);
                            }
                            if (!string.IsNullOrWhiteSpace(RenderPortPngPathArg))
                            {
                                var dlg = win.CreatePortOptionsWindowForCurrentGame();
                                if (dlg is not null)
                                {
                                    dlg.ShowInTaskbar = false;
                                    dlg.ShowActivated = false;
                                    dlg.WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.Manual;
                                    dlg.Position = new PixelPoint(-20000, -20000);
                                    dlg.Width = 900;
                                    dlg.Height = 640;
                                    string portOut = Path.GetFullPath(RenderPortPngPathArg!);
                                    dlg.Opened += (_, _) =>
                                    {
                                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                                        {
                                            try
                                            {
                                                dlg.UpdateLayout();
                                                Directory.CreateDirectory(Path.GetDirectoryName(portOut)!);
                                                using var prtb = new RenderTargetBitmap(new PixelSize(900, 640), new Vector(96, 96));
                                                prtb.Render(dlg);
                                                prtb.Save(portOut);
                                            }
                                            catch (Exception ex2)
                                            {
                                                Console.Error.WriteLine(ex2.ToString());
                                                exitCode = 1;
                                            }
                                            desktop.Shutdown(exitCode);
                                            Environment.Exit(exitCode);
                                        }, Avalonia.Threading.DispatcherPriority.Background);
                                    };
                                    dlg.Show(win);
                                    return;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine(ex.ToString());
                            exitCode = 1;
                        }
                        desktop.Shutdown(exitCode);
                        Environment.Exit(exitCode);
                    }, Avalonia.Threading.DispatcherPriority.Background);
                };
                desktop.MainWindow = win;
            }
            else
            {
                Program.RegisterRunningWindow(win);
                desktop.MainWindow = win;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
