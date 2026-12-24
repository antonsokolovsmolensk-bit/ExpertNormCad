using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace ExpertNormCAD;

/// <summary>Six-stage HCE600 progress driven only by explicit pipeline stage-start events.</summary>
public sealed class Hce600StageProgressPanel : Border
{
    private enum StageState { Waiting, Active, Completed, Failed, Skipped }

    private static readonly string[] Titles =
    {
        "Этап 1 из 6 — Отбор и проверка кадров.",
        "Этап 2 из 6 — Поиск общих точек на снимках (COLMAP Feature Extraction).",
        "Этап 3 из 6 — Связывание кадров (COLMAP Spatial + Sequence Matching).",
        "Этап 4 из 6 — Построение 3D-каркаса и посадка в МСК-25 (COLMAP Mapper + Pose Priors).",
        "Этап 5 из 6 — Построение плотного цветного облака (OpenMVS).",
        "Этап 6 из 6 — Проверка точности и раскладка WORKING / OVERVIEW."
    };

    private static readonly Brush CompletedBrush = new SolidColorBrush(Color.FromRgb(76, 175, 80));
    private static readonly Brush ActiveBrush = new SolidColorBrush(Color.FromRgb(255, 183, 77));
    private static readonly Brush FailedBrush = new SolidColorBrush(Color.FromRgb(239, 83, 80));
    private static readonly Brush WaitingBrush = new SolidColorBrush(Color.FromRgb(144, 164, 174));
    private readonly TextBlock[] _rows = new TextBlock[6];
    private readonly StageState[] _states = new StageState[6];
    private readonly TimeSpan[] _durations = new TimeSpan[6];
    private readonly TextBlock _header = new() { Foreground = Brushes.LightSteelBlue, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _history = new() { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _detailLine = new() { Foreground = Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
    private readonly TextBlock _resourceLine = new() { Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
    private readonly Stopwatch _overall = new();
    private readonly Stopwatch _blockWatch = new();
    private Stopwatch? _stage;
    private readonly DispatcherTimer _timer;
    private int _active = -1;
    private int _block;
    private int _blocks;
    private string _detail = string.Empty;
    private bool _blockFailed;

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
            _rows[i] = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
            stack.Children.Add(_rows[i]);
            _states[i] = StageState.Waiting;
            RenderRow(i);
        }
        stack.Children.Add(_detailLine);
        stack.Children.Add(_resourceLine);
        Child = stack;

        _header.Text = "Этапы блока: ожидание запуска.";
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshActive();
    }

    /// <summary>Report text may update context and queue counters, but never changes the active stage.</summary>
    public void Report(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (message.StartsWith("[РЕСУРСЫ]", StringComparison.OrdinalIgnoreCase))
        {
            _resourceLine.Text = message;
            return;
        }

        var match = Regex.Match(message, @"(?:Блок|POOLED)\s+(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int block) &&
            int.TryParse(match.Groups[2].Value, out int blocks))
        {
            if (_block == 0 && _active == 0 && _stage != null)
            {
                // The global frame-filter pass can begin before the first block token is known.
                // Attach the first block counter without resetting its already-running stage-1 timer.
                _block = block;
                _blocks = blocks;
                _blockWatch.Restart();
                RefreshHeader();
            }
            else if (_block == 0 || block != _block || blocks != _blocks)
                ResetBlock(block, blocks);
        }
        else if (_block == 0 && message.Contains("Пересчитывается блок", StringComparison.OrdinalIgnoreCase))
        {
            ResetBlock(1, 1);
        }

        _detail = message.Length > 180 ? message[..180] + "…" : message;
        _detailLine.Text = _detail;
        RefreshHeader();
    }

    /// <summary>
    /// Starts a stage only when the pipeline explicitly announces its real start.
    /// Backward and duplicate events are ignored. Gaps are marked skipped because the
    /// pipeline reached a later stage without ever starting them (e.g. validated resume).
    /// </summary>
    public void SetActiveStage(int stageIndex)
    {
        if (stageIndex < 1 || stageIndex > 6) return;
        int next = stageIndex - 1;
        if (next <= _active) return;

        CompleteActiveStage();
        for (int i = _active + 1; i < next; i++)
        {
            _states[i] = StageState.Skipped;
            _durations[i] = TimeSpan.Zero;
            RenderRow(i);
        }

        _active = next;
        _states[next] = StageState.Active;
        _stage = Stopwatch.StartNew();
        if (!_overall.IsRunning) _overall.Start();
        if (!_blockWatch.IsRunning) _blockWatch.Start();
        _timer.Start();
        RenderRow(next);
        RefreshHeader();
    }

    /// <summary>Marks a stage skipped only when the pipeline explicitly bypasses it.</summary>
    public void SkipStage(int stageIndex)
    {
        if (stageIndex < 1 || stageIndex > 6) return;
        int index = stageIndex - 1;
        if (index <= _active || _states[index] == StageState.Completed) return;
        _states[index] = StageState.Skipped;
        _durations[index] = TimeSpan.Zero;
        RenderRow(index);
    }

    public void FailActiveStage(string message) => FailActiveStage(_active + 1, message);

    public void FailActiveStage(int stageIndex, string message)
    {
        if (stageIndex < 1 || stageIndex > 6) return;
        int index = stageIndex - 1;
        if (_active != index || _stage == null) return;
        _stage.Stop();
        _durations[index] = _stage.Elapsed;
        _states[index] = StageState.Failed;
        _stage = null;
        _blockFailed = true;
        _detail = "Ошибка этапа: " + (message.Length > 150 ? message[..150] + "…" : message);
        _detailLine.Text = _detail;
        _timer.Stop();
        RenderRow(index);
        RefreshHeader();
    }

    public void Complete()
    {
        CompleteActiveStage();
        _blockWatch.Stop();
        if (_block > 0 && _blockWatch.Elapsed > TimeSpan.Zero)
            _history.Text += (_history.Text.Length == 0 ? string.Empty : "  •  ") +
                (_blockFailed
                    ? $"Блок {_block} завершился с ошибкой за {Format(_blockWatch.Elapsed)}"
                    : $"Блок {_block} завершён за {Format(_blockWatch.Elapsed)}");
        _timer.Stop();
        if (_overall.IsRunning) _overall.Stop();
        RefreshHeader();
        _header.Text = (_blocks > 0 ? $"Блок {_block} из {_blocks}" : "Блок") +
            (_blockFailed ? " завершился с ошибкой" : " завершён") +
            " · время блока " + Format(_blockWatch.Elapsed) + " · общее время " + Format(_overall.Elapsed);
    }

    private void CompleteActiveStage()
    {
        if (_active < 0 || _stage == null) return;
        _stage.Stop();
        _durations[_active] = _stage.Elapsed;
        _states[_active] = StageState.Completed;
        _stage = null;
        RenderRow(_active);
    }

    private void ResetBlock(int block, int blocks)
    {
        CompleteActiveStage();
        if (_blockWatch.IsRunning)
        {
            _blockWatch.Stop();
            if (_block > 0) _history.Text += (_history.Text.Length == 0 ? string.Empty : "  •  ") +
                (_blockFailed
                    ? $"Блок {_block} завершился с ошибкой за {Format(_blockWatch.Elapsed)}"
                    : $"Блок {_block} завершён за {Format(_blockWatch.Elapsed)}");
        }
        _block = block;
        _blocks = blocks;
        _blockFailed = false;
        _active = -1;
        _detail = string.Empty;
        _detailLine.Text = string.Empty;
        _blockWatch.Restart();
        if (!_overall.IsRunning) _overall.Start();
        for (int i = 0; i < 6; i++)
        {
            _states[i] = StageState.Waiting;
            _durations[i] = TimeSpan.Zero;
            RenderRow(i);
        }
        _header.Text = $"Блок {_block} из {_blocks} · подготовка";
    }

    private void RefreshActive()
    {
        if (_active >= 0 && _stage != null)
        {
            _durations[_active] = _stage.Elapsed;
            RenderRow(_active);
        }
        RefreshHeader();
    }

    private void RefreshHeader()
    {
        string block = _blocks > 0 ? $"Блок {_block} из {_blocks}" : (_block > 0 ? $"Блок {_block}" : "Текущий блок");
        _header.Text = $"{block} · время блока {Format(_blockWatch.Elapsed)} · общее время {Format(_overall.Elapsed)}";
    }

    private void RenderRow(int index)
    {
        _rows[index].Inlines.Clear();
        _rows[index].Inlines.Add(new Run(Titles[index]) { Foreground = Brushes.Gainsboro });
        string status;
        Brush color;
        switch (_states[index])
        {
            case StageState.Completed:
                status = "  ✔ Завершён за " + Format(_durations[index]);
                color = CompletedBrush;
                break;
            case StageState.Active:
                status = "  ▶ Выполняется… " + Format(_durations[index]);
                color = ActiveBrush;
                break;
            case StageState.Failed:
                status = "  ✖ Ошибка за " + Format(_durations[index]);
                color = FailedBrush;
                break;
            case StageState.Skipped:
                status = "  ↷ Пропущен";
                color = WaitingBrush;
                break;
            default:
                status = "  ○ Ожидает";
                color = WaitingBrush;
                break;
        }
        _rows[index].Inlines.Add(new Run(status) { Foreground = color, FontWeight = FontWeights.SemiBold });
    }

    private static string Format(TimeSpan value) =>
        $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";
}
