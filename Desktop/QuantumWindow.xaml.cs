using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace ZapretDesktop;

public partial class QuantumWindow : Window
{
    internal record Input(Key Key, int Index = -1);
    internal enum RowKind { Text, Wordmark, Section, Rule, Menu }
    internal record Row(string Text, TerminalScreen.Tone Tone, RowKind Kind = RowKind.Text,
        int Index = -1, bool Selected = false, string? Pix = null);

    private readonly BlockingCollection<Input> keys = new();
    private readonly CancellationTokenSource closed = new();
    private TaskCompletionSource<string?>? prompt;
    private bool inputEnabled = true;
    private bool minimizeToTray = true;
    private bool exitRequested;
    private volatile bool inTray;
    private Forms.NotifyIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private int visibleRows = 24;
    private int visibleColumns = 66;
    internal int VisibleRows => Volatile.Read(ref visibleRows);
    internal int VisibleColumns => Volatile.Read(ref visibleColumns);
    internal bool IsClosing => closed.IsCancellationRequested;
    internal bool IsInTray => inTray;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public QuantumWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            if (SystemParameters.HighContrast) return;
            var dark = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        SizeChanged += (_, _) =>
        {
            ConsolePane.Width = Math.Clamp(ActualWidth * .61, 460, 610);
            ConsolePane.Margin = ActualHeight < 605 ? new Thickness(22, 13, 22, 13) : new Thickness(28, 24, 28, 21);
            Viewport.Padding = ActualHeight < 605 ? new Thickness(15, 11, 15, 10) : new Thickness(20, 16, 20, 12);
        };
        Viewport.SizeChanged += (_, _) =>
        {
            Volatile.Write(ref visibleRows, Math.Max(9, (int)((Viewport.ActualHeight - 24) / 22)));
            Volatile.Write(ref visibleColumns, Math.Max(31, (int)((Viewport.ActualWidth - 46) / 8)));
        };
        PreviewKeyDown += (_, e) => TranslateKey(e);
        SubmitPrompt.Click += (_, _) => FinishPrompt(PromptEntry.Text);
        BackButton.Click += (_, _) =>
        {
            if (prompt is not null) FinishPrompt(null);
            else Enqueue(new Input(Key.Escape));
        };
        Closed += (_, _) =>
        {
            closed.Cancel();
            prompt?.TrySetCanceled(closed.Token);
            if (tray is not null)
            {
                tray.Visible = false;
                tray.ContextMenuStrip?.Dispose();
                tray.Dispose();
                trayIcon?.Dispose();
            }
        };
    }

    internal void SetCloseMode(bool hide) => Dispatcher.Invoke(() => minimizeToTray = hide);

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || exitRequested || !minimizeToTray) return;
        e.Cancel = true;
        _ = Dispatcher.BeginInvoke(HideInTray);
    }

    internal void HideInTray()
    {
        if (!minimizeToTray || exitRequested || IsClosing || inTray) return;
        if (tray is null)
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Quantum;component/Assets/Quantum.ico"))!.Stream;
            using var icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
            trayIcon = (System.Drawing.Icon)icon.Clone();
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Открыть Quantum", null, (_, _) => Dispatcher.BeginInvoke(RestoreFromTray));
            menu.Items.Add("Выход", null, (_, _) => Dispatcher.BeginInvoke(ExitApplication));
            tray = new Forms.NotifyIcon { Icon = trayIcon, Text = "Quantum", ContextMenuStrip = menu };
            tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreFromTray);
        }
        tray.Visible = true;
        inTray = true;
        Hide();
    }

    internal void RestoreFromTray()
    {
        if (!inTray || IsClosing) return;
        inTray = false;
        if (tray is not null) tray.Visible = false;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void ExitApplication()
    {
        if (IsClosing) return;
        exitRequested = true;
        Close();
    }

    internal Input? Poll(int timeout)
    {
        return keys.TryTake(out var key, timeout, closed.Token) ? key : null;
    }

    internal void Present(Row[] rows, string hint = "↑ ↓ Выбор     Enter Открыть     Esc Назад", bool acceptKeys = true)
    {
        if (IsClosing) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (prompt is not null) return;
            inputEnabled = acceptKeys;
            BackButton.IsEnabled = acceptKeys;
            Render(rows, hint);
        }, DispatcherPriority.Background);
    }

    internal string? Ask(Row[] rows, string label)
    {
        var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        closed.Token.ThrowIfCancellationRequested();
        Dispatcher.Invoke(() =>
        {
            Render(rows, "Enter Подтвердить     Esc Отмена");
            prompt = response;
            BackButton.IsEnabled = true;
            PromptEntry.Text = "";
            PromptLabel.Text = label;
            PromptPanel.Visibility = Visibility.Visible;
            PromptEntry.Focus();
        });
        return response.Task.WaitAsync(closed.Token).GetAwaiter().GetResult();
    }

    internal void CopyText(string text) => Dispatcher.Invoke(() => Clipboard.SetText(text));

    private void TranslateKey(KeyEventArgs e)
    {
        if (prompt is not null)
        {
            if (e.Key == Key.Enter) FinishPrompt(PromptEntry.Text);
            else if (e.Key == Key.Escape) FinishPrompt(null);
            else return;
            e.Handled = true;
            return;
        }
        if (!inputEnabled) return;
        var key = e.Key;
        if (key == Key.Enter && ReferenceEquals(Keyboard.FocusedElement, BackButton))
        {
            Enqueue(new Input(Key.Escape));
            e.Handled = true;
            return;
        }
        if (key == Key.Enter && Keyboard.FocusedElement is Button { Tag: int focusedIndex })
        {
            Enqueue(new Input(key, focusedIndex));
            e.Handled = true;
            return;
        }
        var number = key is >= Key.D1 and <= Key.D9 ? key - Key.D1 :
            key is >= Key.NumPad1 and <= Key.NumPad9 ? key - Key.NumPad1 : -1;
        if (number < 0 && key is not (Key.Up or Key.Down or Key.Enter or Key.Escape or Key.Home or Key.End or Key.PageUp or Key.PageDown))
            return;
        Enqueue(new Input(key, number));
        e.Handled = true;
    }

    private void FinishPrompt(string? value)
    {
        if (prompt is null) return;
        var response = prompt;
        prompt = null;
        PromptPanel.Visibility = Visibility.Collapsed;
        Focus();
        response.TrySetResult(value);
    }

    private void Enqueue(Input input)
    {
        if (!IsClosing && inputEnabled) keys.Add(input);
    }

    private Brush ColorFor(TerminalScreen.Tone tone) => (Brush)FindResource(tone switch
    {
        TerminalScreen.Tone.Accent => "Accent", TerminalScreen.Tone.Muted => "Muted",
        TerminalScreen.Tone.Warning => "Warning", _ => "Text"
    });

    private void Render(Row[] rows, string hint)
    {
        if (IsClosing) return;
        Footer.Text = hint;
        BackButton.Content = hint.EndsWith("Выход", StringComparison.Ordinal) ? "× Выход" : "‹ Назад";
        var oldOffset = Viewport.VerticalOffset;
        var focusedIndex = (Keyboard.FocusedElement as Button)?.Tag as int?;
        var compact = ActualHeight < 605;
        Rows.Children.Clear();
        Button? selected = null;
        foreach (var row in rows)
        {
            if (row.Kind == RowKind.Rule)
            {
                Rows.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 6, 0, 8), Background = (Brush)FindResource("Line") });
                continue;
            }
            if (row.Kind == RowKind.Menu)
            {
                var button = MakeButton(row, compact);
                Rows.Children.Add(button);
                if (row.Selected) selected = button;
                continue;
            }
            Rows.Children.Add(new TextBlock
            {
                Text = row.Text,
                Foreground = ColorFor(row.Tone),
                FontSize = row.Kind == RowKind.Wordmark ? compact ? 14 : 18 : row.Kind == RowKind.Section ? 17 : 14,
                FontWeight = row.Kind is RowKind.Wordmark or RowKind.Section ? FontWeights.Bold : FontWeights.Normal,
                TextWrapping = row.Kind == RowKind.Wordmark ? TextWrapping.NoWrap : TextWrapping.Wrap,
                Margin = row.Kind == RowKind.Wordmark ? new Thickness(0) : new Thickness(0, 1, 0, 2),
                LineHeight = row.Kind == RowKind.Wordmark ? compact ? 14 : 18 : row.Text.Length == 0 ? 5 : double.NaN,
                LineStackingStrategy = row.Kind == RowKind.Wordmark || row.Text.Length == 0
                    ? LineStackingStrategy.BlockLineHeight : LineStackingStrategy.MaxHeight
            });
        }
        Viewport.ScrollToVerticalOffset(oldOffset);
        selected?.BringIntoView();
        if (focusedIndex.HasValue && prompt is null) selected?.Focus();
    }

    private Button MakeButton(Row row, bool compact)
    {
        var fill = row.Selected ? ColorFor(TerminalScreen.Tone.Accent) : new SolidColorBrush(Color.FromArgb(95, 31, 56, 38));
        var ink = row.Selected ? new SolidColorBrush(Color.FromRgb(14, 33, 18)) : ColorFor(TerminalScreen.Tone.Text);
        var button = new Button
        {
            Style = (Style)FindResource("ConsoleButton"),
            Margin = compact ? new Thickness(0, 1, 0, 1) : new Thickness(0, 2, 0, 2),
            MinHeight = row.Pix is null ? 31 : compact ? 30 : 42,
            Padding = new Thickness(9, 3, 10, 3), Background = fill, Foreground = ink, Tag = row.Index
        };
        var layout = new DockPanel();
        if (row.Pix is not null)
        {
            var icon = new TextBlock
            {
                Text = row.Pix, Foreground = row.Selected ? ink : ColorFor(TerminalScreen.Tone.Accent),
                FontSize = 12, LineHeight = 12,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Width = 45, VerticalAlignment = VerticalAlignment.Center
            };
            layout.Children.Add(icon);
        }
        layout.Children.Add(new TextBlock
        {
            Text = (row.Selected ? "› " : "  ") + row.Text, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        AutomationProperties.SetName(button, row.Text);
        button.Content = layout;
        button.Click += (_, _) => Enqueue(new Input(Key.Enter, row.Index));
        return button;
    }
}
