using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Golem.Play.Services;

public static class LinuxX11WindowHelper
{
    private const int RevertToPointerRoot = 1;
    private const int WmNormalState = 1;

    private static class Native
    {
        private const string LibX11 = "libX11.so.6";

        [DllImport(LibX11)]
        public static extern nint XOpenDisplay(nint displayName);

        [DllImport(LibX11)]
        public static extern int XCloseDisplay(nint display);

        [DllImport(LibX11)]
        public static extern nint XDefaultRootWindow(nint display);

        [DllImport(LibX11, CharSet = CharSet.Ansi)]
        public static extern nint XInternAtom(
            nint display,
            string atomName,
            [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

        [DllImport(LibX11)]
        public static extern int XQueryTree(
            nint display,
            nint window,
            out nint rootReturn,
            out nint parentReturn,
            out nint childrenReturn,
            out uint nchildrenReturn);

        [DllImport(LibX11)]
        public static extern int XGetGeometry(
            nint display,
            nint drawable,
            out nint rootReturn,
            out int xReturn,
            out int yReturn,
            out uint widthReturn,
            out uint heightReturn,
            out uint borderWidthReturn,
            out uint depthReturn);

        [DllImport(LibX11)]
        public static extern int XGetWindowProperty(
            nint display,
            nint window,
            nint property,
            nint longOffset,
            nint longLength,
            [MarshalAs(UnmanagedType.Bool)] bool delete,
            nint reqType,
            out nint actualTypeReturn,
            out int actualFormatReturn,
            out nuint nitemsReturn,
            out nuint bytesAfterReturn,
            out nint propReturn);

        [DllImport(LibX11)]
        public static extern int XFree(nint data);

        [DllImport(LibX11)]
        public static extern int XLowerWindow(nint display, nint window);

        [DllImport(LibX11)]
        public static extern int XRaiseWindow(nint display, nint window);

        [DllImport(LibX11)]
        public static extern int XSetInputFocus(nint display, nint focus, int revertTo, nint time);

        [DllImport(LibX11)]
        public static extern int XFlush(nint display);
    }

    public static nint TryGetX11WindowId(TopLevel? topLevel)
    {
        if (!OperatingSystem.IsLinux() || topLevel is null)
        {
            return 0;
        }

        try
        {
            IPlatformHandle? handle = topLevel.TryGetPlatformHandle();
            if (handle is not null
                && handle.Handle != 0
                && string.Equals(handle.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase))
            {
                return handle.Handle;
            }
        }
        catch
        {
        }

        return 0;
    }

    public static HashSet<nint> SnapshotMappedTopLevelWindows(nint excludeWindowId = 0)
    {
        var result = new HashSet<nint>();
        if (!OperatingSystem.IsLinux())
        {
            return result;
        }

        nint dpy = 0;
        try
        {
            dpy = Native.XOpenDisplay(0);
            if (dpy == 0)
            {
                return result;
            }

            foreach ((nint win, int width, int height, bool isMapped) in EnumerateTopLevelWindows(dpy))
            {
                if (win == 0 || win == excludeWindowId)
                {
                    continue;
                }
                if (isMapped || (width >= 100 && height >= 100))
                {
                    result.Add(win);
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (dpy != 0)
            {
                try { _ = Native.XCloseDisplay(dpy); } catch { }
            }
        }

        return result;
    }

    public static bool LowerWindow(nint windowId)
    {
        if (!OperatingSystem.IsLinux() || windowId == 0)
        {
            return false;
        }

        nint dpy = 0;
        try
        {
            dpy = Native.XOpenDisplay(0);
            if (dpy == 0)
            {
                return false;
            }

            _ = Native.XLowerWindow(dpy, windowId);
            _ = Native.XFlush(dpy);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (dpy != 0)
            {
                try { _ = Native.XCloseDisplay(dpy); } catch { }
            }
        }
    }

    public static bool RaiseAndFocusWindow(nint windowId)
    {
        if (!OperatingSystem.IsLinux() || windowId == 0)
        {
            return false;
        }

        nint dpy = 0;
        try
        {
            dpy = Native.XOpenDisplay(0);
            if (dpy == 0)
            {
                return false;
            }

            _ = Native.XRaiseWindow(dpy, windowId);
            _ = Native.XSetInputFocus(dpy, windowId, RevertToPointerRoot, 0);
            _ = Native.XFlush(dpy);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (dpy != 0)
            {
                try { _ = Native.XCloseDisplay(dpy); } catch { }
            }
        }
    }

    public static async Task HandOffFocusToNewGameWindowAsync(
        nint golemWindowId,
        IReadOnlySet<nint> preLaunchWindows,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            nint focusedGameWin = 0;

            while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                nint candidate = FindAndFocusNewGameWindow(golemWindowId, preLaunchWindows);
                if (candidate != 0)
                {
                    focusedGameWin = candidate;
                    break;
                }

                await Task.Delay(150, ct).ConfigureAwait(false);
            }

            if (focusedGameWin != 0 && !ct.IsCancellationRequested)
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested)
                {
                    _ = FindAndFocusNewGameWindow(golemWindowId, preLaunchWindows);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    internal static nint SelectNewGameWindow(
        IEnumerable<(nint WindowId, int Width, int Height, bool IsMapped)> currentWindows,
        nint golemWindowId,
        IReadOnlySet<nint> preLaunchWindows)
    {
        nint bestId = 0;
        long bestArea = 0;

        foreach ((nint windowId, int width, int height, bool isMapped) in currentWindows)
        {
            if (windowId == 0 || windowId == golemWindowId) continue;
            if (preLaunchWindows.Contains(windowId)) continue;
            if (!isMapped || width < 100 || height < 100) continue;

            long area = (long)width * height;
            if (area > bestArea)
            {
                bestArea = area;
                bestId = windowId;
            }
        }

        return bestId;
    }

    private static nint FindAndFocusNewGameWindow(nint golemWindowId, IReadOnlySet<nint> preLaunchWindows)
    {
        nint dpy = 0;
        try
        {
            dpy = Native.XOpenDisplay(0);
            if (dpy == 0)
            {
                return 0;
            }

            List<(nint WindowId, int Width, int Height, bool IsMapped)> windows = EnumerateTopLevelWindows(dpy);
            nint gameWin = SelectNewGameWindow(windows, golemWindowId, preLaunchWindows);
            if (gameWin == 0)
            {
                return 0;
            }

            if (golemWindowId != 0)
            {
                _ = Native.XLowerWindow(dpy, golemWindowId);
            }
            _ = Native.XRaiseWindow(dpy, gameWin);
            _ = Native.XSetInputFocus(dpy, gameWin, RevertToPointerRoot, 0);
            _ = Native.XFlush(dpy);
            return gameWin;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (dpy != 0)
            {
                try { _ = Native.XCloseDisplay(dpy); } catch { }
            }
        }
    }

    private static List<(nint WindowId, int Width, int Height, bool IsMapped)> EnumerateTopLevelWindows(nint dpy)
    {
        var list = new List<(nint, int, int, bool)>();
        nint root = Native.XDefaultRootWindow(dpy);
        if (root == 0)
        {
            return list;
        }

        nint wmStateAtom = Native.XInternAtom(dpy, "WM_STATE", onlyIfExists: true);
        nint childrenPtr = 0;
        try
        {
            if (Native.XQueryTree(dpy, root, out _, out _, out childrenPtr, out uint count) == 0 || childrenPtr == 0)
            {
                return list;
            }

            for (int i = 0; i < (int)count; i++)
            {
                nint child = Marshal.ReadIntPtr(childrenPtr, i * IntPtr.Size);
                if (child == 0) continue;

                int geomOk = Native.XGetGeometry(
                    dpy,
                    child,
                    out _,
                    out _,
                    out _,
                    out uint w,
                    out uint h,
                    out _,
                    out _);
                if (geomOk == 0) continue;

                bool isMapped = IsWindowMappedViaWmState(dpy, child, wmStateAtom, fallback: w >= 100 && h >= 100);
                list.Add((child, (int)w, (int)h, isMapped));
            }
        }
        finally
        {
            if (childrenPtr != 0)
            {
                try { _ = Native.XFree(childrenPtr); } catch { }
            }
        }

        return list;
    }

    private static bool IsWindowMappedViaWmState(nint dpy, nint win, nint wmStateAtom, bool fallback)
    {
        if (wmStateAtom == 0)
        {
            return fallback;
        }

        nint propPtr = 0;
        try
        {
            int status = Native.XGetWindowProperty(
                dpy,
                win,
                wmStateAtom,
                0,
                2,
                delete: false,
                0,
                out _,
                out int actualFormat,
                out nuint nitems,
                out _,
                out propPtr);
            if (status == 0 && propPtr != 0 && actualFormat == 32 && nitems >= 1)
            {
                long state = Marshal.ReadIntPtr(propPtr, 0).ToInt64();
                return state == WmNormalState;
            }
        }
        catch
        {
        }
        finally
        {
            if (propPtr != 0)
            {
                try { _ = Native.XFree(propPtr); } catch { }
            }
        }

        return false;
    }
}
