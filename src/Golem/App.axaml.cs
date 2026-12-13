using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Golem.Play;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            bool headlessRender = !string.IsNullOrWhiteSpace(Program.RenderPngPathArg) || Program.SelfTestArg;
            var win = new MainWindow(Program.ExplicitDataDir, Program.ExplicitPort, headlessRender);

            if (headlessRender)
            {
                int w = Program.RenderWidthArg ?? (Program.SelfTestArg ? 1920 : 1180);
                int h = Program.RenderHeightArg ?? (Program.SelfTestArg ? 1200 : 760);
                win.ShowInTaskbar = false;
                win.ShowActivated = false;
                win.WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.Manual;
                win.Position = new PixelPoint(-20000, -20000);
                win.Width = w;
                win.Height = h;
                win.Opened += (_, _) =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        int exitCode = 0;
                        try
                        {
                            if (Program.SelfTestArg)
                            {
                                exitCode = win.RunUiSelfTest(w, h, Program.RenderPngPathArg) ? 0 : 1;
                            }
                            else
                            {
                                win.ApplyCliViewArgs(Program.InitialViewArg, Program.InitialGameIdArg, Program.InitialDetailTabArg);
                                string outPath = Path.GetFullPath(Program.RenderPngPathArg!);
                                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                                win.UpdateLayout();
                                using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
                                rtb.Render(win);
                                rtb.Save(outPath);
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine(ex.ToString());
                            exitCode = 1;
                        }
                        desktop.Shutdown(exitCode);
                        Environment.Exit(exitCode);
                    }, DispatcherPriority.Background);
                };
            }
            else if (Services.SteamShortcutService.IsRunningInsideGamingMode())
            {
                win.WindowState = Avalonia.Controls.WindowState.FullScreen;
            }

            desktop.MainWindow = win;
            Program.RequestShutdownCallback = () => Dispatcher.UIThread.Post(() =>
            {
                try { win.Close(); } catch { }
                try { desktop.Shutdown(0); } catch { }
            });
        }

        base.OnFrameworkInitializationCompleted();
    }
}
