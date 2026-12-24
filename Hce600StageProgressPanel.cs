using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ExpertNormCAD;

/// <summary>Human-readable six-stage HCE600 progress with per-stage and overall elapsed time.</summary>
public sealed class Hce600StageProgressPanel : Border
{
    private static readonly string[] Titles =
    {
        "Этап 1 из 6 — Отбор и проверка кадров: дубли стоянок, завалы вешки, GNSS-выбросы и смазанные снимки.",
        "Этап 2 из 6 — Поиск общих точек на снимках (COLMAP Feature Extraction).",
        "Этап 3 из 6 — Связывание соседних кадров (COLMAP Spatial + Sequence Matching); наиболее тяжёлый этап CPU.",
        "Этап 4 из 6 — Построение 3D-каркаса и посадка в МСК-25 (COLMAP Mapper + Pose Priors).",
        "Этап 5 из 6 — Построение плотного цветного облака (OpenMVS Level 1 / Level 0).",
        "Этап 6 из 6 — Проверка точности и раскладка WORKING / OVERVIEW (план ≤ 5 см, высота ≤ 8 см, буфер 10 м)."
    };
    private readonly TextBlock[] _rows = new TextBlock[6];
    private readonly TextBlock _header = new() { Foreground = Brushes.LightSteelBlue, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly Stopwatch _overall = new();
    private readonly Stopwatch _blockWatch = new();
    private readonly TextBlock _history = new() { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private Stopwatch? _stage;
    private readonly DispatcherTimer _timer;
    private int _active = -1;
    private int _block = 0, _blocks = 0;
    private string _detail = string.Empty;

    public Hce600StageProgressPanel()
    {
        Background = new SolidColorBrush(Color.FromRgb(10, 20, 36));
        BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105));
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(10);
        Margin = new Thickness(0, 8, 0, 4);
        var stack = new StackPanel();
        stack.Children.Add(_header);
        stack.Children.Add(_history);
        for (int i = 0; i < 6; i++)
        {
            _rows[i] = new TextBlock { Text = Titles[i] + "  ○ Ожидает", Foreground = Brushes.LightGray,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
            stack.Children.Add(_rows[i]);
        }
        Child = stack;
        _header.Text = "Этапы блока: ожидание запуска.";
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshActive();
    }

    public void Report(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var match = Regex.Match(message, @"(?:Блок|POOLED)\s+(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int block) &&
            int.TryParse(match.Groups[2].Value, out int blocks))
        {
            if (_block == 0 || block != _block || blocks != _blocks) ResetBlock(block, blocks);
        }
        else if (_block == 0 && message.Contains("Пересчитывается блок", StringComparison.OrdinalIgnoreCase))
            ResetBlock(1, 1);
        int next = DetectStage(message);
        if (_active >= 0 && next == _active) _detail = message.Length > 150 ? message[..150] + "…" : message;
        if (next >= 0 && next != _active)
        {
            if (_active >= 0 && _stage != null)
                _rows[_active].Text = Titles[_active] + "  ✅ Завершён за " + Format(_stage.Elapsed);
            for (int i = Math.Max(0, _active + 1); i < next; i++)
                if (i != _active) _rows[i].Text = Titles[i] + "  ↷ Пропущен / не запускался";
            _active = next;
            _stage = Stopwatch.StartNew();
            if (!_overall.IsRunning) _overall.Start();
            _timer.Start();
        }
        if (_active >= 0) RefreshActive();
    }

    public void Complete()
    {
        CompleteActiveStage();
        _blockWatch.Stop();
        if (_block > 0 && _blockWatch.Elapsed > TimeSpan.Zero)
            _history.Text += (_history.Text.Length == 0 ? string.Empty : "  •  ") +
                $"Блок {_block} завершён за {Format(_blockWatch.Elapsed)}";
        _timer.Stop();
        if (_overall.IsRunning) _overall.Stop();
        _header.Text = (_blocks > 0 ? $"Блок {_block} из {_blocks}" : "Блок завершён") +
            " · время блока " + Format(_blockWatch.Elapsed) + " · общее время " + Format(_overall.Elapsed);
    }

    private void CompleteActiveStage()
    {
        if (_active >= 0 && _stage != null)
            _rows[_active].Text = Titles[_active] + "  ✅ Завершён за " + Format(_stage.Elapsed);
        _stage = null;
    }

    private void ResetBlock(int block, int blocks)
    {
        CompleteActiveStage();
        if (_blockWatch.IsRunning)
        {
            _blockWatch.Stop();
            if (_block > 0) _history.Text += (_history.Text.Length == 0 ? string.Empty : "  •  ") +
                $"Блок {_block} завершён за {Format(_blockWatch.Elapsed)}";
        }
        _block = block; _blocks = blocks; _active = -1; _detail = string.Empty;
        _blockWatch.Restart();
        if (!_overall.IsRunning) _overall.Start();
        _stage = null;
        for (int i = 0; i < 6; i++) _rows[i].Text = Titles[i] + "  ○ Ожидает";
        _header.Text = $"Блок {_block} из {_blocks} · подготовка";
    }

    private void RefreshActive()
    {
        if (_active < 0 || _stage == null) return;
        _rows[_active].Text = Titles[_active] + "  ⏳ Выполняется… " + Format(_stage.Elapsed) +
            (string.IsNullOrWhiteSpace(_detail) ? string.Empty : " · " + _detail);
        string block = _blocks > 0 ? $"Блок {_block} из {_blocks}" : "Текущий блок";
        _header.Text = $"{block} · время блока {Format(_blockWatch.Elapsed)} · общее время {Format(_overall.Elapsed)}";
    }

    private static int DetectStage(string message)
    {
        string s = message.ToLowerInvariant();
        if (s.Contains("smart frame filter") || s.Contains("предварительный отбор") || s.Contains("отбор кадров")) return 0;
        if (s.Contains("feature_extractor") || s.Contains("feature extraction") || s.Contains("извлечение признаков")) return 1;
        if (s.Contains("matches_importer") || s.Contains("sequential_matcher") || s.Contains("spatial + sequence matching") || s.Contains("сопоставление соседних")) return 2;
        if (s.Contains("mapper") || s.Contains("pose prior") || s.Contains("pose_priors") || s.Contains("построение sparse")) return 3;
        if (s.Contains("openmvs") || s.Contains("densif") || s.Contains("image_undistorter") || s.Contains("dense reconstruction")) return 4;
        if (s.Contains("working") || s.Contains("overview") || s.Contains("zone splitter") || s.Contains("georeference") || s.Contains("геопривяз") || s.Contains("точности камер")) return 5;
        return -1;
    }

    private static string Format(TimeSpan value) => $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";
}
