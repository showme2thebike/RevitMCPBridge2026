using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RevitMCPBridge2026.Connect
{
    /// <summary>
    /// A small "this is working" note shown while a Connect command keeps Revit busy (Publish Set exports the sheets and
    /// uploads them on Revit's own thread, about a minute for a full set, with nothing on screen until 2026-12-09).
    /// It has no buttons and takes no input. Each Show/Update paints once before the caller goes back to work, because the
    /// caller is about to block the thread that would normally repaint it.
    /// </summary>
    internal sealed class ProgressNote : IDisposable
    {
        private Window _win;
        private TextBlock _text;

        public static ProgressNote Show(IntPtr owner, string title, string text)
        {
            var note = new ProgressNote();
            try
            {
                note._text = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
                var panel = new StackPanel { Margin = new Thickness(20) };
                panel.Children.Add(note._text);
                panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 6, Margin = new Thickness(0, 14, 0, 0) });
                note._win = new Window
                {
                    Title = title, Content = panel, Width = 440, SizeToContent = SizeToContent.Height,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false, Topmost = true, WindowStyle = WindowStyle.ToolWindow,
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                };
                try { if (owner != IntPtr.Zero) new System.Windows.Interop.WindowInteropHelper(note._win).Owner = owner; } catch { }
                note._win.Show();
                Paint();
            }
            catch { note._win = null; }   // a progress note must never be the reason a publish fails
            return note;
        }

        public void Update(string text)
        {
            try { if (_win != null && _text != null) { _text.Text = text; Paint(); } } catch { }
        }

        public void Close()
        {
            try { _win?.Close(); } catch { }
            _win = null;
        }

        public void Dispose() => Close();

        // Let WPF lay out and draw what was just set, then return to the caller.
        private static void Paint()
        {
            try { Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { })); } catch { }
        }
    }
}
