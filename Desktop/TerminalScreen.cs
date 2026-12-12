using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using static ZapretDesktop.QuantumWindow.RowKind;

namespace ZapretDesktop;

internal sealed class TerminalScreen(QuantumWindow window)
{
    internal enum Tone { Text, Muted, Accent, Warning }
    private readonly List<QuantumWindow.Row> rows = [];
    private static readonly string[][] Glyphs =
    [
        ["00000", "00100", "10101", "01110"],
        ["00000", "11000", "11111", "11111"],
        ["00000", "01110", "10101", "01110"],
        ["00000", "01110", "11111", "01110"],
        ["00000", "10101", "01110", "10101"],
        ["00000", "00100", "11110", "00100"]
    ];

    private static readonly string Wordmark = BuildWordmark();

    internal void Clear() => rows.Clear();
    internal void Line(string text = "", Tone tone = Tone.Text) => rows.Add(new QuantumWindow.Row(
        new string(text.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).TrimStart(), tone));

    internal void Heading(string path, bool graphical)
    {
        rows.Add(graphical
            ? new QuantumWindow.Row(Wordmark, Tone.Accent, QuantumWindow.RowKind.Wordmark)
            : new QuantumWindow.Row(path, Tone.Accent, Section));
        rows.Add(new QuantumWindow.Row("", Tone.Muted, Rule));
    }

    internal int Choose(string[] items, Action drawHeader, Func<string>? state = null, bool graphical = false,
        bool home = false, Func<bool>? interrupt = null)
    {
        var position = 0;
        var redraw = true;
        string? lastLayout = null;
        while (true)
        {
            if (interrupt?.Invoke() == true || window.IsClosing) return -1;
            var pages = graphical ? items.Length : Math.Max(2, window.VisibleRows - 7);
            var layout = $"{window.VisibleRows}:{window.VisibleColumns}:{state?.Invoke()}";
            if (redraw || layout != lastLayout)
            {
                Clear();
                drawHeader();
                var start = position / pages * pages;
                for (var index = start; index < Math.Min(items.Length, start + pages); index++)
                {
                    var pix = graphical ? Pixels(index, 0) + "\n" + Pixels(index, 2) : null;
                    rows.Add(new QuantumWindow.Row($"{index + 1,2}  {Clean(items[index])}", Tone.Text,
                        QuantumWindow.RowKind.Menu, index, position == index, pix));
                }
                var exit = home ? "Выход" : "Назад";
                var hint = $"↑ ↓ Выбор     Enter Открыть     Esc {exit}";
                if (items.Length > pages) hint += $"     {position + 1}/{items.Length} · PgUp / PgDn";
                window.Present(rows.ToArray(), hint);
                redraw = false;
                lastLayout = layout;
            }
            var input = window.Poll(100);
            if (input is null) continue;
            if (input.Index >= 0)
            {
                if (input.Index < items.Length) return input.Index;
                continue;
            }
            if (input.Key == Key.Escape) return -1;
            if (input.Key == Key.Enter) return position;
            var next = input.Key switch
            {
                Key.Up => position == 0 ? items.Length - 1 : position - 1,
                Key.Down => (position + 1) % items.Length,
                Key.Home => 0, Key.End => items.Length - 1,
                Key.PageUp => Math.Max(0, position - pages),
                Key.PageDown => Math.Min(items.Length - 1, position + pages),
                _ => position
            };
            if (position != next) { position = next; redraw = true; }
        }
    }

    private static string Clean(string text) => new string(text.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());

    private static string Pixels(int glyph, int row)
    {
        var shape = Glyphs[glyph % Glyphs.Length];
        return PackPixels(shape[row], shape[row + 1]);
    }

    private static string BuildWordmark()
    {
        string[][] letters =
        [
            ["01110","11011","11011","11011","11011","01111","00001","00000"],
            ["11011","11011","11011","11011","11011","01110","00000","00000"],
            ["01110","11011","11011","11111","11011","11011","00000","00000"],
            ["10001","11001","11001","10101","10011","10001","00000","00000"],
            ["11111","11111","00100","00100","00100","00100","00000","00000"],
            ["11011","11011","11011","11011","11011","01110","00000","00000"],
            ["10001","11011","11111","10101","10001","10001","00000","00000"]
        ];
        return string.Join("\n", Enumerable.Range(0, 4)
            .Select(i => string.Join(" ", letters.Select(letter => PackPixels(letter[i * 2], letter[i * 2 + 1]))).TrimEnd()));
    }

    private static string PackPixels(string top, string bottom) => new(Enumerable.Range(0, top.Length)
        .Select(i => (top[i] == '1', bottom[i] == '1') switch
        {
            (true, true) => '█', (true, false) => '▀', (false, true) => '▄', _ => ' '
        }).ToArray());

    internal string? Read(string label) => window.Ask(Context(), label);
    internal void Copy(string text) => window.CopyText(text);
    internal void SetCloseMode(bool hide) => window.SetCloseMode(hide);
    internal bool IsInTray => window.IsInTray;

    internal void Progress(string message)
    {
        Line(message, Tone.Muted);
        window.Present(Context(), "Выполняется операция…", acceptKeys: false);
    }

    internal void BenchmarkProgress(string profile, List<string> checks)
    {
        Clear();
        Heading("Автоматический подбор профиля", false);
        Line(profile, Tone.Accent);
        foreach (var check in checks.TakeLast(Math.Max(1, window.VisibleRows - 4)))
            Line(check);
        window.Present(Context(), "Идёт проверка…", acceptKeys: false);
    }

    internal void Pause()
    {
        window.Present(Context(), "Enter / Esc  ·  назад");
        while (window.Poll(150)?.Key is not (Key.Enter or Key.Escape)) { }
    }

    private QuantumWindow.Row[] Context() => rows.Select(row =>
        row.Kind == QuantumWindow.RowKind.Menu
            ? row with { Kind = QuantumWindow.RowKind.Text, Selected = false, Tone = row.Selected ? Tone.Accent : Tone.Muted }
            : row).ToArray();
}
