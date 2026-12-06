using System.Diagnostics;
using System.Windows.Automation;

using LiveCaptionsTranslator.apis;

namespace LiveCaptionsTranslator.utils
{
    public static class LiveCaptionsHandler
    {
        public static readonly string PROCESS_NAME = "LiveCaptions";
        private static AutomationElement? captionsTextBlock;

        private static nint GetHwnd(AutomationElement window) => new((long)window.Current.NativeWindowHandle);

        public static AutomationElement LaunchLiveCaptions()
        {
            foreach (var p in Process.GetProcessesByName(PROCESS_NAME))
            {
                p.Kill();
                p.WaitForExit();
            }
            var process = Process.Start(PROCESS_NAME);

            AutomationElement? window = null;
            for (int attempts = 0; window == null || window.Current.ClassName != "LiveCaptionsDesktopWindow"; attempts++)
            {
                window = AutomationElement.RootElement.FindFirst(
                    TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id));
                if (attempts > 10000)
                    throw new Exception("Failed to launch LiveCaptions!");
            }
            return window;
        }

        public static void KillLiveCaptions(AutomationElement window)
        {
            WindowsAPI.GetWindowThreadProcessId(GetHwnd(window), out int processId);
            var process = Process.GetProcessById(processId);
            process.Kill();
            process.WaitForExit();
        }

        public static void HideLiveCaptions(AutomationElement window)
        {
            nint hWnd = GetHwnd(window);
            int exStyle = WindowsAPI.GetWindowLong(hWnd, WindowsAPI.GWL_EXSTYLE);
            WindowsAPI.ShowWindow(hWnd, WindowsAPI.SW_MINIMIZE);
            WindowsAPI.SetWindowLong(hWnd, WindowsAPI.GWL_EXSTYLE, exStyle | WindowsAPI.WS_EX_TOOLWINDOW);
        }

        public static void RestoreLiveCaptions(AutomationElement window)
        {
            nint hWnd = GetHwnd(window);
            int exStyle = WindowsAPI.GetWindowLong(hWnd, WindowsAPI.GWL_EXSTYLE);
            WindowsAPI.SetWindowLong(hWnd, WindowsAPI.GWL_EXSTYLE, exStyle & ~WindowsAPI.WS_EX_TOOLWINDOW);
            WindowsAPI.ShowWindow(hWnd, WindowsAPI.SW_RESTORE);
            WindowsAPI.SetForegroundWindow(hWnd);
        }

        public static void FixLiveCaptions(AutomationElement window)
        {
            nint hWnd = GetHwnd(window);
            if (!WindowsAPI.GetWindowRect(hWnd, out RECT rect))
                throw new Exception("Unable to get the window rectangle of LiveCaptions!");
            if ((rect.Left < 0 || rect.Top < 0 || rect.Right - rect.Left < 100 || rect.Bottom - rect.Top < 100) &&
                !WindowsAPI.MoveWindow(hWnd, 800, 600, 600, 200, true))
                throw new Exception("Failed to fix LiveCaptions!");
        }

        public static string GetCaptions(AutomationElement window)
        {
            captionsTextBlock ??= FindElementByAId(window, "CaptionsTextBlock");
            try { return captionsTextBlock?.Current.Name ?? ""; }
            catch (ElementNotAvailableException)
            {
                captionsTextBlock = null;
                throw;
            }
        }

        public static AutomationElement? FindElementByAId(
            AutomationElement window, string automationId, CancellationToken token = default)
        {
            try
            {
                return window.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
            }
            catch (Exception ex) when (ex is OperationCanceledException or NullReferenceException)
            {
                return null;
            }
        }
    }
}
