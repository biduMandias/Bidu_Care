using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace BiduCare;

public partial class MainWindow : Window
{
    private readonly bool _reduceMotion = !SystemParameters.ClientAreaAnimation;
    private readonly DispatcherTimer _spinTimer;
    private readonly RotateTransform _ringRotation = new(0, 142, 142);
    private readonly List<Path> _segments = new();
    private Path? _progressArc;
    private CancellationTokenSource? _scanCts;
    private bool _scanning;
    private double _diskPct = -1, _memPct = -1;
    private DateTime? _lastAnalysis;
    private readonly CleanupEngine _engine = CleanupEngine.Default();
    private List<CleanupEngine.CategoryScan> _cleanScans = new();
    private readonly Dictionary<string, CheckBox> _categoryChecks = new();
    private readonly Dictionary<string, Border> _categoryRows = new();
    private string? _previewCategoryId;
    private bool _cleanBusy;
    private string? _lastOperationId;
    private readonly bool _elevated = StartupEngine.IsElevated();
    private bool _startupBusy;
    private DefenderEngine.DefenderStatus? _defenderStatus;
    private readonly Dictionary<string, CheckBox> _browserChecks = new();
    private CancellationTokenSource? _defenderCts;
    private bool _defenderScanning;

    // Brushes do tema atual (recursos de App.xaml): trocar de tema
    // muda a cor deles e a interface inteira acompanha.
    private static Brush Accent => ThemeManager.Brush("Accent");
    private static Brush AccentDim => ThemeManager.Brush("AccentDim");
    private static Brush OkBrush => ThemeManager.Brush("Ok");
    private static Brush WarnBrush => ThemeManager.Brush("Warn");
    private static Brush MutedBrush => ThemeManager.Brush("Muted");
    private static Brush TextBrush => ThemeManager.Brush("Text");
    private static Brush LineBrush => ThemeManager.Brush("Border");

    public MainWindow()
    {
        InitializeComponent();
        if (_elevated)
        {
            StartupModeText.Text = "Modo administrador";
            UninstallModeText.Text = "Modo administrador";
            StatusMode.Text = "Modo administrador · Pronto";
        }
        ApplyTheme(_settings.Theme, save: false);
        AutoUpdateToggle.IsChecked = _settings.AutoUpdateCheck;
        UpdateVersionText.Text =
            $"Versão instalada: v{UpdaterEngine.Format(CurrentVersion)}";
        Loaded += (_, _) =>
        {
            ApplyTheme(_settings.Theme, save: false);
            if (_settings.AutoUpdateCheck)
                _ = CheckForUpdateAsync(manual: false);
        };
        BuildBrowserChecks();
        BuildConfigRows();
        _spinTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _spinTimer.Tick += (_, _) => _ringRotation.Angle = (_ringRotation.Angle + 1.6) % 360;
        SizeChanged += (_, _) => ApplyBars();
        StateChanged += (_, _) =>
            MaxButton.Content = WindowState == WindowState.Maximized ? "❐" : "▢";
    }

    // ---------------- Barra de título ----------------
    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ---------------- Anel do botão ----------------
    private static Point Polar(double center, double radius, double degrees)
    {
        double rad = (degrees - 90) * Math.PI / 180.0;
        return new Point(center + radius * Math.Cos(rad), center + radius * Math.Sin(rad));
    }

    private static Path Arc(double center, double radius, double startDeg, double sweepDeg,
                            Brush stroke, double thickness)
    {
        var figure = new PathFigure { StartPoint = Polar(center, radius, startDeg), IsClosed = false };
        figure.Segments.Add(new ArcSegment(
            Polar(center, radius, startDeg + sweepDeg),
            new Size(radius, radius), 0, sweepDeg > 180, SweepDirection.Clockwise, true));
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return new Path
        {
            Data = geometry,
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = null
        };
    }

    private void DrawRing()
    {
        RingCanvas.Children.Clear();
        _segments.Clear();
        var inner = new Ellipse
        {
            Width = 224, Height = 224,
            Stroke = ThemeManager.Brush("RingStroke"),
            StrokeThickness = 1.5,
            Fill = ThemeManager.Brush("RingFill")
        };
        Canvas.SetLeft(inner, 30);
        Canvas.SetTop(inner, 30);
        RingCanvas.Children.Add(inner);

        var ringHost = new Canvas { Width = 284, Height = 284, RenderTransform = _ringRotation };
        foreach (double start in new[] { 8.0, 98.0, 188.0, 278.0 })
        {
            var seg = Arc(142, 128, start, 68, AccentDim, 11);
            _segments.Add(seg);
            ringHost.Children.Add(seg);
            // tick curto no vão, como no mockup aprovado
            ringHost.Children.Add(Arc(142, 128, start + 76, 7, AccentDim, 11));
        }
        RingCanvas.Children.Add(ringHost);
        _progressArc = Arc(142, 128, 0, 0.01, Accent, 11);
        _progressArc.Visibility = Visibility.Collapsed;
        RingCanvas.Children.Add(_progressArc);
    }

    private void SetRingBrush(Brush brush)
    {
        foreach (var seg in _segments) seg.Stroke = brush;
        foreach (var child in ((Canvas)RingCanvas.Children[1]).Children.OfType<Path>())
            child.Stroke = brush;
    }

    private void Analyze_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_scanning) return;
        SetRingBrush(Accent);
        if (_reduceMotion) return;
        _spinTimer.Start();
        AnimateScale(1.03);
    }

    private void Analyze_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_scanning) return;
        _spinTimer.Stop();
        SetRingBrush(AccentDim);
        if (!_reduceMotion) AnimateScale(1.0);
    }

    private void Analyze_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_scanning && !_reduceMotion) AnimateScale(0.98);
    }

    private void Analyze_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_scanning) _ = StartAnalysisAsync();
    }

    private void Analyze_KeyDown(object sender, KeyEventArgs e)
    {
        if (!_scanning && (e.Key == Key.Enter || e.Key == Key.Space))
            _ = StartAnalysisAsync();
    }

    private void AnimateScale(double to)
    {
        AnalyzeScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(to, TimeSpan.FromMilliseconds(160)));
        AnalyzeScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(to, TimeSpan.FromMilliseconds(160)));
    }

    // Navegadores individuais na tela Cuidar (v1.2.5): um checkbox
    // por navegador detectado; desmarcar tira ele da análise inteira
    // (cache e privacidade). Seleção salva nas configurações.
    private void BuildBrowserChecks()
    {
        BrowserChecks.Children.Clear();
        _browserChecks.Clear();
        var detected = CleanupEngine.DetectBrowsers();
        if (detected.Count == 0)
        {
            BrowserHint.Text = "Nenhum navegador detectado neste PC.";
            return;
        }
        foreach (var b in detected)
        {
            var check = new CheckBox
            {
                Content = b.Name,
                IsChecked = _settings.IsBrowserEnabled(b.Id),
                Margin = new Thickness(0, 0, 26, 0),
                Tag = b.Id,
            };
            check.Checked += BrowserCheck_Changed;
            check.Unchecked += BrowserCheck_Changed;
            _browserChecks[b.Id] = check;
            BrowserChecks.Children.Add(check);
        }
    }

    private void BrowserCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox check || check.Tag is not string id) return;
        _settings.SetBrowserEnabled(id, check.IsChecked == true);
        try { _settings.Save(); } catch { }
    }

    private List<CleanupEngine.BrowserDef> SelectedBrowsers() =>
        CleanupEngine.DetectBrowsers()
            .Where(b => !_browserChecks.TryGetValue(b.Id, out var c) || c.IsChecked == true)
            .ToList();

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        // Checked dispara durante InitializeComponent (IsChecked no XAML),
        // antes de ModeFull/AnalyzeSub existirem — ignorar até a janela pronta.
        if (!IsLoaded || AnalyzeSub == null || ModeFull == null || _scanning) return;
        bool fullMode = ModeFull.IsChecked == true;
        AnalyzeSub.Text = fullMode ? "verificação completa" : "verificação rápida";
        if (ModeHint != null)
            ModeHint.Text = fullMode
                ? "Completa: todos os perfis e caches, temporários do Windows, " +
                  "todos os atalhos, inicialização detalhada e todos os discos fixos."
                : "Rápida: só o essencial — temporários do usuário, cache principal, " +
                  "até 400 atalhos e disco C:.";
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _scanCts?.Cancel();

    // ---------------- Análise (somente leitura) ----------------
    private enum FindingState { Ok, Warn, Info, Unknown }
    private record Finding(string Title, string Detail, FindingState State,
        string Examined = "");

    private async Task StartAnalysisAsync()
    {
        bool full = ModeFull.IsChecked == true;
        var steps = new List<(string Stage, Func<CancellationToken, Task<Finding>> Run)>();

        if (OptTemp.IsChecked == true)
            steps.Add(("Procurando arquivos temporários…", ct => Task.Run(() =>
            {
                var st = SystemInfo.TempStats(ct, full);
                return new Finding("Arquivos temporários",
                    st.Bytes > 0 ? $"{SystemInfo.Fmt(st.Bytes)} de temporários com mais de 24h" +
                                   (full ? " (usuário + Windows)" : " do usuário")
                                 : "Nada relevante encontrado",
                    st.Bytes > 500L * 1024 * 1024 ? FindingState.Warn : FindingState.Ok,
                    $"{SystemInfo.Num(st.Items)} arquivos em {st.Folders} pasta(s)");
            }, ct)));
        var detectedBrowsers = SelectedBrowsers();
        foreach (var browser in detectedBrowsers)
            {
                var b = browser;
                steps.Add(($"Medindo cache do {b.Name}…", ct => Task.Run(() =>
                {
                    var st = SystemInfo.CategoryStats(ct, full, $"cache-{b.Id}");
                    return new Finding($"Cache do {b.Name}",
                        st.Bytes > 0 ? $"{SystemInfo.Fmt(st.Bytes)} de cache" +
                                       (full ? $" ({b.Profiles.Count} perfil(is), todos os caches)"
                                             : " (cache principal)")
                                     : "Nada relevante encontrado",
                        st.Bytes > 1024L * 1024 * 1024 ? FindingState.Warn : FindingState.Ok,
                        $"{SystemInfo.Num(st.Items)} arquivos em {st.Folders} pasta(s)");
                }, ct)));
        }
        if (OptStartup.IsChecked == true)
            steps.Add(("Conferindo inicialização…", _ => Task.Run(() =>
            {
                var s = SystemInfo.Startup();
                if (!s.Ok) return new Finding("Inicialização", "Não verificado neste marco", FindingState.Unknown);
                string detail = $"{s.Count} programa(s) abrem com o Windows";
                if (full)
                {
                    var items = StartupEngine.ListItems().Items;
                    int high = items.Count(i => i.Enabled &&
                        i.Impact == "Alto");
                    detail += $" · {high} de alto impacto · {items.Count} entradas examinadas";
                }
                if (s.ExitLagTaskFound) detail += " · tarefa do ExitLag reconhecida e protegida";
                return new Finding("Inicialização", detail,
                    s.Count > 12 ? FindingState.Warn : FindingState.Info,
                    full ? "registro, pastas e tarefas de logon" : "contagem de ativos");
            })));
        if (OptDefender.IsChecked == true)
            steps.Add(("Verificando o Defender…", _ => Task.Run(() =>
            {
                var d = SystemInfo.Defender();
                return new Finding("Defender", d.Text,
                    !d.Verified ? FindingState.Unknown : d.Attention ? FindingState.Warn : FindingState.Ok);
            })));
        if (OptUpdate.IsChecked == true)
            steps.Add(("Verificando o Windows Update…", _ => Task.Run(() =>
                SystemInfo.RebootPending()
                    ? new Finding("Windows Update", "Reinício pendente pra concluir atualização", FindingState.Warn)
                    : new Finding("Windows Update",
                        "Sem reinício pendente · busca de atualizações não verificada nesta versão",
                        FindingState.Unknown))));
        if (OptShortcuts.IsChecked == true)
            steps.Add(("Procurando atalhos quebrados…", ct => Task.Run(() =>
            {
                var s = SystemInfo.BrokenShortcuts(ct, full);
                if (!s.Ok) return new Finding("Atalhos quebrados", "Não verificado neste marco", FindingState.Unknown);
                return new Finding("Atalhos quebrados",
                    s.Broken == 0 ? $"Nenhum nos {s.Checked} atalhos conferidos"
                                  : $"{s.Broken} de {s.Checked} atalhos apontam pra alvo que não existe",
                    s.Broken > 0 ? FindingState.Warn : FindingState.Ok,
                    $"{SystemInfo.Num(s.Checked)} atalhos conferidos" +
                    (full ? " (todos)" : " (até 400)"));
            }, ct)));
        if (OptPrivacy.IsChecked == true)
            foreach (var browser in detectedBrowsers.Where(b => !b.CacheOnly))
            {
                var b = browser;
                steps.Add(($"Medindo privacidade do {b.Name}…", ct => Task.Run(() =>
                {
                    var st = SystemInfo.CategoryStats(ct, full,
                        $"priv-cookies-{b.Id}", $"priv-history-{b.Id}");
                    return new Finding($"Privacidade do {b.Name}",
                        $"Cookies, sessões e histórico ocupam {SystemInfo.Fmt(st.Bytes)} · " +
                        "senhas nunca são apagadas",
                        FindingState.Info,
                        $"{SystemInfo.Num(st.Items)} arquivos em {st.Folders} locais");
                }, ct)));
            }
        if (OptDisk.IsChecked == true)
            steps.Add(("Medindo espaço em disco…", _ => Task.Run(() =>
            {
                if (full)
                {
                    var disks = SpaceEngine.EnumerateDisks()
                        .Where(d => d.Kind == SpaceEngine.DiskKind.Fixo && d.Ready)
                        .ToList();
                    if (disks.Count == 0)
                        return new Finding("Espaço em disco", "Nenhum disco fixo acessível",
                            FindingState.Unknown);
                    string detail = string.Join(" · ", disks.Select(d =>
                        $"{d.Letter} {SystemInfo.Fmt(d.Free)} livres de {SystemInfo.Fmt(d.Total)}"));
                    bool tight = disks.Any(d => d.Total > 0 && 100.0 * d.Free / d.Total < 10);
                    return new Finding("Espaço em disco", detail,
                        tight ? FindingState.Warn : FindingState.Ok,
                        $"{disks.Count} disco(s) fixo(s) examinado(s)");
                }
                var d = SystemInfo.DiskC();
                if (!d.Ok) return new Finding("Espaço em disco", "Não verificado neste marco", FindingState.Unknown);
                double freePct = 100.0 * d.Free / d.Total;
                return new Finding("Espaço em disco",
                    $"{SystemInfo.Fmt(d.Free)} livres de {SystemInfo.Fmt(d.Total)} no disco C:",
                    freePct < 10 ? FindingState.Warn : FindingState.Ok,
                    "disco C: (Completa examina todos os fixos)");
            })));

        if (steps.Count == 0)
        {
            AnalyzeStage.Text = "Marca pelo menos um item pra analisar.";
            return;
        }

        _scanning = true;
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;
        _spinTimer.Stop();
        SetRingBrush(AccentDim);
        _progressArc!.Visibility = Visibility.Visible;
        StopButton.Visibility = Visibility.Visible;
        SetOptionsEnabled(false);

        var findings = new List<Finding>();
        bool cancelled = false;
        try
        {
            for (int i = 0; i < steps.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                AnalyzeStage.Text = $"Etapa {i + 1} de {steps.Count}: {steps[i].Stage}";
                UpdateProgress(i, steps.Count);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var finding = await steps[i].Run(ct);
                sw.Stop();
                string secs = sw.Elapsed.TotalSeconds.ToString("0.0",
                    System.Globalization.CultureInfo.GetCultureInfo("pt-BR"));
                findings.Add(finding with
                {
                    Examined = (finding.Examined.Length > 0
                        ? finding.Examined + " · " : "") + $"{secs} s"
                });
                AnalyzeStage.Text =
                    $"✓ {finding.Title}: {findings[^1].Examined}";
                UpdateProgress(i + 1, steps.Count);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            _scanning = false;
            StopButton.Visibility = Visibility.Collapsed;
            SetOptionsEnabled(true);
        }

        if (cancelled)
        {
            ResetButton("Análise interrompida. Nada foi alterado.");
            return;
        }

        _lastAnalysis = DateTime.Now;
        int attention = findings.Count(f => f.State == FindingState.Warn);
        // fecha o anel em verde ou âmbar, como no desenho aprovado
        _progressArc!.Stroke = attention > 0 ? WarnBrush : OkBrush;
        AnalyzeTitle.Text = "✓";
        AnalyzeSub.Text = attention > 0 ? "atenção" : "tudo certo";
        AnalyzeStage.Text = "Análise concluída. Nada foi apagado ainda.";
        StatusLeft.Text = $"Última análise: hoje às {_lastAnalysis:HH:mm}";
        _engine.AppendHistory(new CleanupEngine.HistoryEntry
        {
            Type = "analise",
            Title = full ? "Análise completa concluída" : "Análise rápida concluída",
            Detail = attention == 0 ? "Nenhum item de atenção"
                     : attention == 1 ? "1 item de atenção"
                                      : $"{attention} itens de atenção",
        });
        await Task.Delay(_reduceMotion ? 150 : 800);
        ShowResult(findings, full);
        ResetButton("Pronto pra analisar o PC. Nada é apagado sem tua revisão.");
    }

    private void UpdateProgress(int done, int total)
    {
        double pct = total == 0 ? 0 : 100.0 * done / total;
        AnalyzeTitle.Text = $"{pct:0}%";
        AnalyzeSub.Text = "analisando";
        double sweep = Math.Max(0.01, pct / 100.0 * 359.9);
        var arc = Arc(142, 128, 0, sweep, Accent, 11);
        _progressArc!.Data = arc.Data;
    }

    private void ResetButton(string stage)
    {
        _progressArc!.Visibility = Visibility.Collapsed;
        _progressArc.Stroke = Accent;
        AnalyzeTitle.Text = "ANALISAR";
        AnalyzeSub.Text = ModeFull.IsChecked == true ? "verificação completa" : "verificação rápida";
        AnalyzeStage.Text = stage;
        SetRingBrush(AccentDim);
        if (!_reduceMotion) AnimateScale(1.0);
    }

    private void SetOptionsEnabled(bool enabled)
    {
        foreach (var c in new CheckBox[] { OptTemp, OptStartup, OptDefender,
                                           OptUpdate, OptShortcuts, OptPrivacy, OptDisk })
            c.IsEnabled = enabled;
        foreach (var c in _browserChecks.Values) c.IsEnabled = enabled;
        ModeFast.IsEnabled = ModeFull.IsEnabled = enabled;
    }

    // ---------------- Resultado ----------------
    private void ShowResult(List<Finding> findings, bool full)
    {
        int attention = findings.Count(f => f.State == FindingState.Warn);
        int unknown = findings.Count(f => f.State == FindingState.Unknown);
        ResultSubtitle.Text = (full ? "Verificação completa" : "Verificação rápida") +
                              $" concluída às {DateTime.Now:HH:mm} · somente leitura";
        ResultHeadline.Text = attention == 0 ? "Tudo certo por aqui" : "Quase tudo certo";
        ResultSummary.Text = attention == 0
            ? "Nenhum item pede atenção" + (unknown > 0 ? $" · {unknown} não verificado(s)" : "")
            : attention == 1 ? "1 item pede tua atenção"
                             : $"{attention} itens pedem tua atenção";
        var ringBrush = attention > 0 ? WarnBrush : OkBrush;
        ResultRing.Stroke = ringBrush;

        FindingsPanel.Children.Clear();
        foreach (var f in findings)
            FindingsPanel.Children.Add(FindingRow(f));
        ShowScreen(ScreenResultado, NavCuidar);
    }

    private Border FindingRow(Finding f)
    {
        var (symbol, brush, label) = f.State switch
        {
            FindingState.Ok => ("✓", OkBrush, "OK"),
            FindingState.Warn => ("!", WarnBrush, "Atenção"),
            FindingState.Info => ("i", Accent, "Info"),
            _ => ("?", MutedBrush, "Não verificado")
        };
        var grid = new Grid { Margin = new Thickness(20, 14, 20, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badge = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
            BorderBrush = brush, BorderThickness = new Thickness(1.5),
            Child = new TextBlock
            {
                Text = symbol, Foreground = brush, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        grid.Children.Add(badge);

        var texts = new StackPanel { Margin = new Thickness(6, 0, 12, 0) };
        texts.Children.Add(new TextBlock { Text = f.Title, FontSize = 15.5, FontWeight = FontWeights.SemiBold });
        texts.Children.Add(new TextBlock
        {
            Text = f.Detail, Foreground = MutedBrush, Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        if (f.Examined.Length > 0)
            texts.Children.Add(new TextBlock
            {
                Text = "Examinado: " + f.Examined, Foreground = MutedBrush,
                FontSize = 12.5, Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var state = new TextBlock
        {
            Text = label, Foreground = brush, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold
        };
        Grid.SetColumn(state, 2);
        grid.Children.Add(state);

        return new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
    }

    private void ResultBack_Click(object sender, RoutedEventArgs e) => ShowScreen(ScreenCuidar, NavCuidar);
    private void ResultPanel_Click(object sender, RoutedEventArgs e)
    {
        ShowScreen(ScreenPainel, NavPainel);
        _ = LoadPanelAsync();
    }
    private void ResultClean_Click(object sender, RoutedEventArgs e)
    {
        ShowScreen(ScreenLimpeza, NavLimpeza);
        _ = ScanCleanAsync();
    }

    // ---------------- Painel ----------------
    private async void RefreshPanel_Click(object sender, RoutedEventArgs e) => await LoadPanelAsync();

    private async Task LoadPanelAsync()
    {
        var disk = SystemInfo.DiskC();
        if (disk.Ok)
        {
            double usedPct = 100.0 * (disk.Total - disk.Free) / disk.Total;
            _diskPct = usedPct;
            DiskText.Text = $"{SystemInfo.Fmt(disk.Free)} livres de {SystemInfo.Fmt(disk.Total)}";
            DiskPct.Text = $"{usedPct:0}% usado";
            bool low = disk.Free < disk.Total / 10;
            DiskBadgeText.Text = low ? "⚠ pouco espaço" : "● OK";
            DiskBadgeText.Foreground = low ? WarnBrush : OkBrush;
        }
        else
        {
            DiskText.Text = "Não foi possível ler o disco C:";
            DiskBadgeText.Text = "não verificado";
            DiskBadgeText.Foreground = MutedBrush;
        }

        var mem = SystemInfo.Memory();
        if (mem.Ok)
        {
            _memPct = 100.0 * mem.Used / mem.Total;
            MemText.Text = $"{SystemInfo.Fmt(mem.Used)} de {SystemInfo.Fmt(mem.Total)}";
            MemPct.Text = $"{_memPct:0}% em uso";
        }
        else MemText.Text = "Não foi possível ler a memória";
        ApplyBars();

        UptimeText.Text = $"Ligado há {SystemInfo.Uptime()}";
        CpuText.Text = "…";
        var cpuTask = SystemInfo.CpuPercentAsync(CancellationToken.None);

        PanelRows.Children.Clear();
        AddPanelRow("Defender", "Lendo…", MutedBrush);
        AddPanelRow("Windows Update", "Lendo…", MutedBrush);
        AddPanelRow("Limpeza potencial", "Estimando…", MutedBrush);
        AddPanelRow("Inicialização", "Contando…", MutedBrush);
        AddPanelRow("Quarentena", "Lendo…", MutedBrush);
        AddPanelRow("Última ação", "Lendo…", MutedBrush);
        MemoryRows.Children.Clear();
        AddMemoryRow("Lendo processos…", null, 0);

        var defender = await Task.Run(DefenderEngine.Status);
        _defenderStatus = defender;
        if (!_defenderScanning) UpdateDefenderCard(defender);
        var startup = await Task.Run(SystemInfo.Startup);
        bool reboot = SystemInfo.RebootPending();
        long cleanEstimate = await Task.Run(() =>
            SystemInfo.TempSize(CancellationToken.None) +
            SystemInfo.BrowserCacheSize(CancellationToken.None));
        int? cpu = await cpuTask;
        CpuText.Text = cpu.HasValue ? $"{cpu}%" : "não verificado";
        var topMemory = await Task.Run(() => SystemInfo.TopMemoryProcesses(8));
        var quarantine = await Task.Run(() => _engine.ListQuarantine());
        var history = await Task.Run(() => _engine.LoadHistory());

        PanelRows.Children.Clear();
        AddPanelRow("Defender", defender.Summary,
            !defender.Verified ? MutedBrush : defender.Attention ? WarnBrush : OkBrush);
        AddPanelRow("Windows Update",
            reboot ? "Reinício pendente pra concluir atualização"
                   : "Sem reinício pendente · busca de atualizações não verificada nesta versão",
            reboot ? WarnBrush : MutedBrush);
        AddPanelRow("Limpeza potencial",
            $"{SystemInfo.Fmt(cleanEstimate)} estimados (temporários + cache) · revisar na Limpeza",
            cleanEstimate > 1024L * 1024 * 1024 ? WarnBrush : TextBrush);
        AddPanelRow("Inicialização",
            startup.Ok
                ? $"{startup.Count} programa(s)" + (startup.ExitLagTaskFound ? " · ExitLag protegido" : "")
                : "Não verificado neste marco",
            startup.Ok ? TextBrush : MutedBrush);
        long quarantineBytes = quarantine.Sum(m => m.StoredBytes);
        AddPanelRow("Quarentena",
            quarantine.Count == 0
                ? "Vazia"
                : $"{SystemInfo.Fmt(quarantineBytes)} · expira {WhenText(quarantine.Min(m => m.ExpiresAt))}",
            quarantine.Count == 0 ? MutedBrush : TextBrush);
        AddPanelRow("Última ação",
            history.Count == 0 ? "Nenhuma ainda"
                               : $"{history[0].Title} · {WhenText(history[0].At)}",
            history.Count == 0 ? MutedBrush : TextBrush);

        MemoryRows.Children.Clear();
        if (!topMemory.Ok || topMemory.Top.Count == 0)
        {
            AddMemoryRow("Não verificado", null, 0);
        }
        else
        {
            long max = topMemory.Top[0].WorkingSet;
            foreach (var process in topMemory.Top)
                AddMemoryRow(
                    process.Count > 1 ? $"{process.Name} ({process.Count} processos)" : process.Name,
                    SystemInfo.Fmt(process.WorkingSet),
                    max > 0 ? (double)process.WorkingSet / max : 0);
        }

        if (reboot)
        {
            PanelAlertText.Text = "⚠ Atenção: há um reinício pendente pra concluir uma atualização do Windows.";
            PanelAlert.Visibility = Visibility.Visible;
        }
        else if (disk.Ok && disk.Free < disk.Total / 10)
        {
            PanelAlertText.Text = $"⚠ Atenção: só {SystemInfo.Fmt(disk.Free)} livres no disco C:.";
            PanelAlert.Visibility = Visibility.Visible;
        }
        else PanelAlert.Visibility = Visibility.Collapsed;
    }

    // ---------------- Defender (v1.1.0) ----------------
    // Quem verifica é o Defender; o Bidu Care só dispara a varredura
    // rápida oficial (MpCmdRun) e mostra o resultado com honestidade.
    private void UpdateDefenderCard(DefenderEngine.DefenderStatus status)
    {
        DefenderStateText.Text = status.Summary;
        DefenderStateText.Foreground = !status.Verified ? MutedBrush
            : status.Attention ? WarnBrush : OkBrush;
        var parts = new List<string>();
        parts.Add(status.SignatureVersion != null
            ? $"Assinaturas {status.SignatureVersion}" +
              (status.SignatureUpdated.HasValue
                  ? $" · atualizadas {WhenText(status.SignatureUpdated.Value)}"
                  : "")
            : "Versão das assinaturas não verificada");
        parts.Add(status.LastScan.HasValue
            ? $"Última verificação concluída {WhenText(status.LastScan.Value)}"
            : "Última verificação não verificada");
        if (status.State == DefenderEngine.DefenderState.Disabled)
            parts.Add("Com o Defender desativado, a varredura dele não roda daqui — " +
                      "se outro antivírus é o principal, usa a verificação dele; " +
                      "senão, reativa na Segurança do Windows.");
        else if (status.MpCmdRunPath == null)
            parts.Add("Não achei o MpCmdRun.exe oficial, então não dá pra " +
                      "disparar a varredura daqui.");
        DefenderDetailText.Text = string.Join(" · ", parts);
        DefenderScanButton.IsEnabled = status.CanScan && !_defenderScanning;
        DefenderScanButton.Content = "Verificar agora";
        DefenderCancelButton.Visibility = Visibility.Collapsed;
        DefenderCancelButton.IsEnabled = true;
    }

    private async void DefenderScan_Click(object sender, RoutedEventArgs e)
    {
        if (_defenderScanning) return;
        var status = _defenderStatus ?? await Task.Run(DefenderEngine.Status);
        _defenderStatus = status;
        if (!status.CanScan)
        {
            UpdateDefenderCard(status);
            return;
        }
        _defenderScanning = true;
        _defenderCts = new CancellationTokenSource();
        DefenderScanButton.IsEnabled = false;
        DefenderScanButton.Content = "Verificando…";
        DefenderCancelButton.Visibility = Visibility.Visible;
        DefenderStateText.Text = "O Defender está verificando…";
        DefenderStateText.Foreground = TextBrush;
        DefenderDetailText.Text =
            "Varredura rápida oficial do Defender em andamento. " +
            "Pode levar alguns minutos; dá pra cancelar.";
        DefenderResultText.Visibility = Visibility.Collapsed;
        StatusLeft.Text = "Verificação rápida do Defender em andamento…";
        try
        {
            var result = await DefenderEngine.RunQuickScanAsync(
                status.MpCmdRunPath!, _defenderCts.Token);
            string tail = DefenderEngine.OutputTail(result.Output);
            DefenderResultText.Text = result.Detail +
                (tail.Length > 0 ? $"\nDefender: {tail}" : "");
            DefenderResultText.Foreground = result.Outcome switch
            {
                DefenderEngine.ScanOutcome.Clean => OkBrush,
                DefenderEngine.ScanOutcome.ActionNeeded => WarnBrush,
                _ => MutedBrush,
            };
            DefenderResultText.Visibility = Visibility.Visible;
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "defender",
                Title = result.Title,
                Detail = result.Detail +
                    $" (duração {result.Duration.TotalMinutes:0.#} min" +
                    (result.ExitCode.HasValue ? $", código {result.ExitCode.Value}" : "") +
                    ")",
            });
            StatusLeft.Text = result.Title;
        }
        catch (Exception ex)
        {
            DefenderResultText.Text =
                "Não consegui disparar a verificação do Defender. " +
                "Abre a Segurança do Windows e verifica por lá. " +
                $"Detalhe: {ex.Message}";
            DefenderResultText.Foreground = WarnBrush;
            DefenderResultText.Visibility = Visibility.Visible;
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "defender",
                Title = "Verificação do Defender não disparou",
                Detail = ex.Message,
            });
            StatusLeft.Text = "Verificação do Defender não disparou";
        }
        finally
        {
            _defenderScanning = false;
            _defenderCts?.Dispose();
            _defenderCts = null;
            var refreshed = await Task.Run(DefenderEngine.Status);
            _defenderStatus = refreshed;
            UpdateDefenderCard(refreshed);
            // O resultado fica visível depois de atualizar o estado.
            DefenderResultText.Visibility = Visibility.Visible;
        }
    }

    private void DefenderCancel_Click(object sender, RoutedEventArgs e)
    {
        DefenderCancelButton.IsEnabled = false;
        DefenderDetailText.Text = "Pedindo o cancelamento ao Defender…";
        _defenderCts?.Cancel();
    }

    private void OpenWindowsSecurity_Click(object sender, RoutedEventArgs e)
    {
        if (!DefenderEngine.OpenWindowsSecurity())
            StatusLeft.Text = "Não consegui abrir a Segurança do Windows daqui";
    }

    private void ApplyBars()
    {
        if (DiskBar.Parent is Grid dg && dg.ActualWidth > 0 && _diskPct >= 0)
            DiskBar.Width = dg.ActualWidth * _diskPct / 100.0;
        if (MemBar.Parent is Grid mg && mg.ActualWidth > 0 && _memPct >= 0)
            MemBar.Width = mg.ActualWidth * _memPct / 100.0;
    }

    private void AddPanelRow(string title, string right, Brush rightBrush)
    {
        var grid = new Grid { Margin = new Thickness(20, 15, 20, 15) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock { Text = title, FontSize = 15 });
        var value = new TextBlock
        {
            Text = right, Foreground = rightBrush, TextAlignment = TextAlignment.Right,
            TextWrapping = TextWrapping.Wrap, MaxWidth = 520
        };
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        PanelRows.Children.Add(new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        });
    }

    private void AddMemoryRow(string title, string? value, double fraction)
    {
        var grid = new Grid { Margin = new Thickness(20, 11, 20, 11) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.Children.Add(new TextBlock
        {
            Text = title, FontSize = 14.5, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (value != null)
        {
            var barHost = new Grid
            {
                Height = 7, Margin = new Thickness(16, 0, 16, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            barHost.Children.Add(new Border
            {
                Background = ThemeManager.Brush("Border"),
                CornerRadius = new CornerRadius(3.5)
            });
            var fill = new Border
            {
                Background = Accent, CornerRadius = new CornerRadius(3.5),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            barHost.Children.Add(fill);
            barHost.SizeChanged += (_, _) =>
                fill.Width = Math.Max(0, barHost.ActualWidth * Math.Clamp(fraction, 0, 1));
            Grid.SetColumn(barHost, 1);
            grid.Children.Add(barHost);
            var text = new TextBlock
            {
                Text = value, TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(text, 2);
            grid.Children.Add(text);
        }
        MemoryRows.Children.Add(new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        });
    }

    private static string WhenText(DateTime when)
    {
        if (when.Date == DateTime.Today) return $"hoje às {when:HH:mm}";
        if (when.Date == DateTime.Today.AddDays(-1)) return $"ontem às {when:HH:mm}";
        if (when.Date == DateTime.Today.AddDays(1)) return $"amanhã às {when:HH:mm}";
        return $"{when:dd/MM} às {when:HH:mm}";
    }

    // ---------------- Limpeza (marco 2) ----------------
    private async void RescanClean_Click(object sender, RoutedEventArgs e) =>
        await ScanCleanAsync();

    private void CleanCancel_Click(object sender, RoutedEventArgs e) =>
        ShowScreen(ScreenCuidar, NavCuidar);

    private async Task ScanCleanAsync(bool showBrowserWarning = true)
    {
        if (_cleanBusy) return;
        _cleanBusy = true;
        RescanButton.IsEnabled = false;
        CleanButton.IsEnabled = false;
        SelectedSummary.Text = "Analisando categorias…";
        StatusLeft.Text = "Analisando o que dá pra limpar…";
        try
        {
            var categories = CleanupEngine.DefaultCategories();
            _cleanScans = await Task.Run(() =>
                categories.Select(c => _engine.Scan(c, CancellationToken.None)).ToList());
            BuildCategoryRows();
            var first = _cleanScans.FirstOrDefault(s => s.Count > 0) ?? _cleanScans[0];
            SelectPreview(first.Category.Id);
            UpdateSelectedSummary();
            StatusLeft.Text = "Prévia gerada agora · nada foi apagado";
            if (showBrowserWarning) ShowBrowserWarning();
        }
        catch (Exception ex)
        {
            ShowFriendlyError("Não consegui analisar as categorias de limpeza.", ex);
        }
        finally
        {
            _cleanBusy = false;
            RescanButton.IsEnabled = true;
            UpdateSelectedSummary();
        }
    }

    private void ShowBrowserWarning()
    {
        var open = new List<string>();
        foreach (var scan in _cleanScans.Where(s => s.Count > 0))
        {
            foreach (var process in scan.Category.BrowserProcesses)
            {
                if (!SystemInfo.BrowserOpen(process)) continue;
                string name = process switch
                {
                    "chrome" => "Chrome",
                    "msedge" => "Edge",
                    "firefox" => "Firefox",
                    "brave" => "Brave",
                    "opera" => "Opera",
                    "vivaldi" => "Vivaldi",
                    _ => process
                };
                if (!open.Contains(name)) open.Add(name);
            }
        }
        if (open.Count == 0)
        {
            CleanBanner.Visibility = Visibility.Collapsed;
            return;
        }
        CleanBanner.Background = ThemeManager.Brush("BannerBg");
        CleanBanner.BorderBrush = ThemeManager.Brush("BannerBorder");
        CleanBannerText.Foreground = ThemeManager.Brush("BannerText");
        CleanBannerText.Text =
            $"⚠ {string.Join(", ", open)} aberto: arquivos de cache/privacidade em uso serão pulados.";
        CleanUndoButton.Visibility = Visibility.Collapsed;
        CleanBanner.Visibility = Visibility.Visible;
    }

    private void BuildCategoryRows()
    {
        CategoriesPanel.Children.Clear();
        _categoryChecks.Clear();
        _categoryRows.Clear();
        bool privacyHeaderShown = false;
        foreach (var scan in _cleanScans)
        {
            var category = scan.Category;
            if (category.IsPrivacy && !privacyHeaderShown)
            {
                privacyHeaderShown = true;
                CategoriesPanel.Children.Add(new TextBlock
                {
                    Text = "Privacidade — atenção",
                    Foreground = WarnBrush, FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(6, 10, 0, 4)
                });
                CategoriesPanel.Children.Add(new TextBlock
                {
                    Text = "Desmarcado por padrão. Cookies/sessões desconectam sites; " +
                           "histórico apaga o registro de navegação.",
                    Foreground = MutedBrush, FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(6, 0, 6, 6)
                });
            }

            var check = new CheckBox
            {
                IsChecked = category.DefaultChecked && scan.Count > 0,
                IsEnabled = scan.Count > 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            check.Checked += (_, _) => UpdateSelectedSummary();
            check.Unchecked += (_, _) => UpdateSelectedSummary();
            _categoryChecks[category.Id] = check;

            var texts = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
            texts.Children.Add(new TextBlock
            {
                Text = category.Title, FontSize = 15,
                Foreground = scan.Count > 0 ? TextBrush : MutedBrush
            });
            string detail = scan.Count == 0
                ? "Nada encontrado"
                : $"{SystemInfo.Fmt(scan.TotalBytes)} · {SystemInfo.Num(scan.Count)} itens";
            if (scan.RecentSkipped > 0)
                detail += $" · {SystemInfo.Num(scan.RecentSkipped)} recentes pulados";
            texts.Children.Add(new TextBlock
            {
                Text = detail, Foreground = MutedBrush, FontSize = 12.5,
                Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap
            });

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(check);
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);

            var row = new Border
            {
                Child = grid,
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 2),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent
            };
            string id = category.Id;
            row.MouseLeftButtonDown += (_, _) => SelectPreview(id);
            _categoryRows[category.Id] = row;
            CategoriesPanel.Children.Add(row);
        }
        CategoriesPanel.Children.Add(new TextBlock
        {
            Text = "🔒  Senhas nunca são apagadas.",
            Foreground = MutedBrush, Margin = new Thickness(6, 10, 0, 4)
        });
    }

    private void SelectPreview(string categoryId)
    {
        _previewCategoryId = categoryId;
        foreach (var (id, row) in _categoryRows)
        {
            bool selected = id == categoryId;
            row.Background = selected
                ? ThemeManager.Brush("Selected")
                : Brushes.Transparent;
            row.BorderBrush = selected ? AccentDim : Brushes.Transparent;
        }
        var scan = _cleanScans.FirstOrDefault(s => s.Category.Id == categoryId);
        PreviewPanel.Children.Clear();
        if (scan == null)
        {
            PreviewTitle.Text = "Prévia";
            PreviewFooter.Text = "";
            return;
        }
        PreviewTitle.Text = $"Prévia — {scan.Category.Title}";
        const int limit = 200;
        foreach (var item in scan.Items.Take(limit))
            PreviewPanel.Children.Add(PreviewRow(item));
        if (scan.Count == 0)
        {
            PreviewPanel.Children.Add(new TextBlock
            {
                Text = "Nada encontrado nesta categoria.",
                Foreground = MutedBrush, Margin = new Thickness(20, 16, 20, 16)
            });
            PreviewFooter.Text = "";
        }
        else
        {
            string footer = $"Total: {SystemInfo.Fmt(scan.TotalBytes)} em {SystemInfo.Num(scan.Count)} itens"
                ;
            if (scan.Count > limit)
                footer += $" · mostrando os {limit} maiores, + {SystemInfo.Num(scan.Count - limit)} itens menores"
                    ;
            if (scan.RecentSkipped > 0)
                footer += $" · {SystemInfo.Num(scan.RecentSkipped)} arquivos das últimas 24h ficam de fora"
                    ;
            PreviewFooter.Text = footer;
        }
    }

    private Border PreviewRow(CleanupEngine.CleanItem item)
    {
        var grid = new Grid { Margin = new Thickness(20, 10, 20, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        string name = System.IO.Path.GetFileName(item.Path);
        string folder = System.IO.Path.GetDirectoryName(item.Path) ?? "";
        grid.Children.Add(new TextBlock
        {
            Text = name, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = item.Path
        });
        var pathText = new TextBlock
        {
            Text = folder, Foreground = MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = item.Path,
            Margin = new Thickness(12, 0, 12, 0)
        };
        Grid.SetColumn(pathText, 1);
        grid.Children.Add(pathText);
        var size = new TextBlock { Text = SystemInfo.Fmt(item.Size), TextAlignment = TextAlignment.Right };
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);
        var age = new TextBlock
        {
            Text = AgeText(item.ModifiedAt), Foreground = MutedBrush,
            TextAlignment = TextAlignment.Right
        };
        Grid.SetColumn(age, 3);
        grid.Children.Add(age);
        return new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
    }

    private static string AgeText(DateTime modified)
    {
        var age = DateTime.Now - modified;
        if (age.TotalHours < 1) return "agora há pouco";
        if (age.TotalHours < 24) return $"{(int)age.TotalHours} h";
        if (age.TotalDays < 2) return "1 dia";
        if (age.TotalDays < 60) return $"{(int)age.TotalDays} dias";
        return $"{(int)(age.TotalDays / 30)} meses";
    }

    private List<CleanupEngine.CategoryScan> SelectedScans() =>
        _cleanScans.Where(s => s.Count > 0 &&
            _categoryChecks.TryGetValue(s.Category.Id, out var check) &&
            check.IsChecked == true).ToList();

    private void UpdateSelectedSummary()
    {
        if (_cleanScans.Count == 0) return;
        var selected = SelectedScans();
        long bytes = selected.Sum(s => s.TotalBytes);
        int items = selected.Sum(s => s.Count);
        SelectedSummary.Text = selected.Count == 0
            ? "Nada selecionado"
            : $"Selecionado:  {SystemInfo.Fmt(bytes)} em {selected.Count} categoria(s) · {SystemInfo.Num(items)} itens"
                ;
        CleanButton.IsEnabled = !_cleanBusy && selected.Count > 0;
    }

    private bool _quarantineToggleGuard;
    private void QuarantineToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_quarantineToggleGuard || !IsLoaded) return;
        var answer = MessageBox.Show(
            "Sem quarentena, os arquivos selecionados são apagados de vez, " +
            "sem Desfazer.\n\nTem certeza que quer desligar a quarentena?",
            "Bidu Care — apagar de vez",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            _quarantineToggleGuard = true;
            QuarantineToggle.IsChecked = true;
            _quarantineToggleGuard = false;
        }
    }

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        if (_cleanBusy) return;
        var selected = SelectedScans();
        if (selected.Count == 0) return;
        long bytes = selected.Sum(s => s.TotalBytes);
        int items = selected.Sum(s => s.Count);
        bool quarantine = QuarantineToggle.IsChecked == true;
        string categories = string.Join("\n", selected.Select(s =>
            $"• {s.Category.Title}: {SystemInfo.Fmt(s.TotalBytes)} ({SystemInfo.Num(s.Count)} itens)"));
        string message = quarantine
            ? $"Mover pra quarentena (7 dias pra desfazer):\n\n{categories}\n\n" +
              $"Total: {SystemInfo.Fmt(bytes)} em {SystemInfo.Num(items)} itens.\n" +
              "Arquivos em uso serão pulados."
            : $"APAGAR DE VEZ, sem quarentena e sem Desfazer:\n\n{categories}\n\n" +
              $"Total: {SystemInfo.Fmt(bytes)} em {SystemInfo.Num(items)} itens.\n" +
              "Arquivos em uso serão pulados.";
        var answer = MessageBox.Show(message,
            quarantine ? "Bidu Care — confirmar limpeza" : "Bidu Care — apagar de vez",
            MessageBoxButton.YesNo,
            quarantine ? MessageBoxImage.Question : MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        _cleanBusy = true;
        CleanButton.IsEnabled = false;
        RescanButton.IsEnabled = false;
        StatusLeft.Text = "Limpando…";
        try
        {
            var progress = new Progress<(int Done, int Total)>(p =>
                StatusLeft.Text = $"Limpando… {SystemInfo.Num(p.Done)} de {SystemInfo.Num(p.Total)} itens");
            var result = await Task.Run(() =>
                _engine.Clean(selected, quarantine, progress, CancellationToken.None));
            _lastOperationId = result.OperationId;
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "limpeza",
                Title = "Limpeza concluída",
                Detail = $"Liberou {SystemInfo.Fmt(result.BytesFreed)} · " +
                         (quarantine ? "foi pra quarentena (7 dias pra desfazer)"
                                     : "apagado de vez, sem quarentena") +
                         (result.Skipped > 0 ? $" · {SystemInfo.Num(result.Skipped)} pulados (em uso)" : ""),
                OperationId = result.OperationId,
                Bytes = result.BytesFreed,
            });
            _cleanBusy = false;
            await ScanCleanAsync(showBrowserWarning: false);
            ShowCleanResult(result, quarantine);
            StatusLeft.Text = $"Limpeza concluída: {SystemInfo.Fmt(result.BytesFreed)} liberados";
        }
        catch (Exception ex)
        {
            ShowFriendlyError("A limpeza parou no meio. O que já foi movido está na quarentena.", ex);
        }
        finally
        {
            _cleanBusy = false;
            RescanButton.IsEnabled = true;
            UpdateSelectedSummary();
        }
    }

    private void ShowCleanResult(CleanupEngine.CleanResult result, bool quarantine)
    {
        CleanBanner.Background = ThemeManager.Brush("OkBg");
        CleanBanner.BorderBrush = ThemeManager.Brush("OkBorder");
        CleanBannerText.Foreground = ThemeManager.Brush("OkText");
        string text = $"✓ Limpeza concluída: {SystemInfo.Fmt(result.BytesFreed)} liberados " +
                      $"({SystemInfo.Num(result.MovedOrDeleted)} itens)";
        if (result.Skipped > 0)
            text += $" · {SystemInfo.Num(result.Skipped)} pulados por estarem em uso ({SystemInfo.Fmt(result.SkippedBytes)})"
                ;
        text += quarantine
            ? " · guardado na quarentena por 7 dias."
            : " · apagado de vez, sem quarentena.";
        CleanBannerText.Text = text;
        CleanUndoButton.Visibility =
            quarantine && result.OperationId != null && result.MovedOrDeleted > 0
                ? Visibility.Visible : Visibility.Collapsed;
        CleanBanner.Visibility = Visibility.Visible;
    }

    private async void CleanUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_lastOperationId == null || _cleanBusy) return;
        await RestoreOperationAsync(_lastOperationId);
        CleanUndoButton.Visibility = Visibility.Collapsed;
        await ScanCleanAsync(showBrowserWarning: false);
    }

    // ---------------- Histórico e quarentena ----------------
    private void HistTab_Click(object sender, RoutedEventArgs e) => ShowHistoryTab(quarantine: false);
    private void QuarTab_Click(object sender, RoutedEventArgs e) => ShowHistoryTab(quarantine: true);

    private void ShowHistoryTab(bool quarantine)
    {
        HistTab.Tag = quarantine ? null : "selected";
        QuarTab.Tag = quarantine ? "selected" : null;
        HistoryScroll.Visibility = quarantine ? Visibility.Collapsed : Visibility.Visible;
        QuarantineScroll.Visibility = quarantine ? Visibility.Visible : Visibility.Collapsed;
        RefreshHistory();
    }

    private void RefreshHistory()
    {
        var entries = _engine.LoadHistory();
        var quarantine = _engine.ListQuarantine();
        long quarantineBytes = quarantine.Sum(m => m.StoredBytes);
        QuarTab.Content = quarantine.Count == 0
            ? "Quarentena"
            : $"Quarentena ({SystemInfo.Fmt(quarantineBytes)})";
        StatusLeft.Text = "Histórico guardado só neste PC";

        HistoryPanel.Children.Clear();
        if (entries.Count == 0)
        {
            HistoryPanel.Children.Add(new TextBlock
            {
                Text = "Nada por aqui ainda. Análises e limpezas aparecem nesta lista.",
                Foreground = MutedBrush, Margin = new Thickness(20, 18, 20, 18)
            });
        }
        foreach (var entry in entries)
            HistoryPanel.Children.Add(HistoryRow(entry, quarantine));

        QuarantinePanel.Children.Clear();
        if (quarantine.Count == 0)
        {
            QuarantinePanel.Children.Add(new TextBlock
            {
                Text = "Quarentena vazia. Limpezas com quarentena aparecem aqui por 7 dias.",
                Foreground = MutedBrush, Margin = new Thickness(20, 18, 20, 18)
            });
        }
        foreach (var manifest in quarantine)
            QuarantinePanel.Children.Add(QuarantineRow(manifest));

        QuarantineSummary.Text = quarantine.Count == 0
            ? "Quarentena vazia"
            : $"Quarentena: {SystemInfo.Fmt(quarantineBytes)}";
        QuarantineDetail.Text = quarantine.Count == 0
            ? "Restaurar devolve os arquivos ao lugar original."
            : $"Expira {WhenText(quarantine.Min(m => m.ExpiresAt))}. " +
              "Restaurar devolve os arquivos ao lugar original.";
        bool anyExpired = quarantine.Any(m => m.Expired);
        DeleteExpiredButton.Visibility = anyExpired ? Visibility.Visible : Visibility.Collapsed;
        RestoreAllButton.IsEnabled = quarantine.Count > 0;
        DeleteAllQuarantineButton.IsEnabled = quarantine.Count > 0;
    }

    private Border HistoryRow(CleanupEngine.HistoryEntry entry,
                              List<CleanupEngine.Manifest> quarantine)
    {
        var (symbol, brush) = entry.Type switch
        {
            "limpeza" => ("🧹", Accent),
            "restauracao" => ("↩", OkBrush),
            "quarentena" => ("🗑", WarnBrush),
            "inicializacao" => ("⚡", Accent),
            "desinstalacao" => ("🗑", WarnBrush),
            "sobras" => ("🧹", Accent),
            "duplicados" => ("🧹", Accent),
            "defender" => ("🛡", Accent),
            _ => ("🛡", MutedBrush)
        };
        var grid = new Grid { Margin = new Thickness(20, 14, 20, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var badge = new Border
        {
            Width = 42, Height = 42, CornerRadius = new CornerRadius(21),
            BorderBrush = brush, BorderThickness = new Thickness(1.2),
            Background = ThemeManager.Brush("BadgeBg"),
            Child = new TextBlock
            {
                Text = symbol, FontSize = 17,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        grid.Children.Add(badge);
        var texts = new StackPanel { Margin = new Thickness(6, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = entry.Title, FontSize = 15.5, FontWeight = FontWeights.SemiBold });
        texts.Children.Add(new TextBlock
        {
            Text = $"{entry.Detail} · {WhenText(entry.At)}",
            Foreground = MutedBrush, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        bool alreadyUndone = _engine.LoadHistory().Any(e => e.UndoOfId == entry.Id);
        bool canUndo = !alreadyUndone && entry.OperationId != null &&
                       quarantine.Any(m => m.Id == entry.OperationId);
        bool canUndoStartup = !alreadyUndone && entry.Type == "inicializacao" &&
                              entry.StartupSource != null &&
                              entry.StartupValueName != null &&
                              entry.StartupPreviousEnabled != null;
        UIElement action;
        if (canUndo)
        {
            var undo = new Button
            {
                Content = "Desfazer",
                Style = (Style)FindResource("SecondaryButton"),
                VerticalAlignment = VerticalAlignment.Center
            };
            string operationId = entry.OperationId!;
            undo.Click += async (_, _) => await RestoreOperationAsync(operationId);
            action = undo;
        }
        else if (canUndoStartup)
        {
            var undo = new Button
            {
                Content = "Desfazer",
                Style = (Style)FindResource("SecondaryButton"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var captured = entry;
            undo.Click += async (_, _) => await UndoStartupAsync(captured);
            action = undo;
        }
        else
        {
            action = new TextBlock
            {
                Text = entry.Type is "analise" or "defender" ? "Registro" : "Sem desfazer",
                Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center
            };
        }
        Grid.SetColumn(action, 2);
        grid.Children.Add(action);
        return new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
    }

    private Border QuarantineRow(CleanupEngine.Manifest manifest)
    {
        var grid = new Grid { Margin = new Thickness(20, 14, 20, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        string label = manifest.Categories.FirstOrDefault() ?? "";
        texts.Children.Add(new TextBlock
        {
            Text = manifest.IsOrphan
                ? $"Quarentena órfã · {WhenText(manifest.CreatedAt)}"
                : label.StartsWith("Sobras de") || label == "Arquivos duplicados"
                ? $"{label} · {WhenText(manifest.CreatedAt)}"
                : $"Limpeza de {WhenText(manifest.CreatedAt)}",
            FontSize = 15.5, FontWeight = FontWeights.SemiBold
        });
        string expiry = manifest.IsOrphan
            ? "sem manifesto: dá pra apagar, não dá pra restaurar"
            : manifest.Expired
            ? $"expirou {WhenText(manifest.ExpiresAt)}"
            : $"expira {WhenText(manifest.ExpiresAt)}";
        texts.Children.Add(new TextBlock
        {
            Text = $"{SystemInfo.Fmt(manifest.StoredBytes)} · {SystemInfo.Num(manifest.StoredCount)} itens · "
                    +
                   $"{string.Join(", ", manifest.Categories)} · {expiry}",
            Foreground = manifest.Expired ? WarnBrush : MutedBrush,
            Margin = new Thickness(0, 2, 12, 0), TextWrapping = TextWrapping.Wrap
        });
        grid.Children.Add(texts);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var restore = new Button
        {
            Content = "Restaurar",
            Style = (Style)FindResource("SecondaryButton")
        };
        string id = manifest.Id;
        restore.IsEnabled = !manifest.IsOrphan;
        if (manifest.IsOrphan)
            restore.ToolTip = "Sem manifesto não há como saber o lugar original";
        restore.Click += async (_, _) => await RestoreOperationAsync(id);
        var delete = new Button
        {
            Content = "Apagar agora",
            Style = (Style)FindResource("DangerButton"),
            Margin = new Thickness(10, 0, 0, 0)
        };
        delete.Click += async (_, _) => await DeleteQuarantineAsync(new[] { manifest });
        buttons.Children.Add(restore);
        buttons.Children.Add(delete);
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);
        return new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
    }

    private async Task RestoreOperationAsync(string operationId)
    {
        if (_cleanBusy) return;
        _cleanBusy = true;
        StatusLeft.Text = "Restaurando da quarentena…";
        try
        {
            var result = await Task.Run(() => _engine.Restore(operationId, CancellationToken.None));
            var extras = await Task.Run(() =>
                UninstallerEngine.RestoreExtras(_engine, operationId));
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "restauracao",
                Title = "Limpeza desfeita",
                Detail = $"{SystemInfo.Num(result.Restored)} arquivos restaurados ({SystemInfo.Fmt(result.BytesRestored)})"
                     +
                    (result.Conflicts > 0
                        ? $" · {result.Conflicts} não restaurados porque já existia arquivo no lugar"
                        : "") +
                    (result.Failed > 0 ? $" · {result.Failed} falharam" : ""),
                Bytes = result.BytesRestored,
            });
            StatusLeft.Text = $"Restaurados {SystemInfo.Num(result.Restored)} arquivos da quarentena";
            if (result.Conflicts > 0 || result.Failed > 0)
                MessageBox.Show(
                    $"{SystemInfo.Num(result.Restored)} arquivos foram restaurados.\n" +
                    (result.Conflicts > 0
                        ? $"{result.Conflicts} ficaram na quarentena porque já existia um arquivo no lugar original (nada foi sobrescrito).\n"
                        : "") +
                    (result.Failed > 0 ? $"{result.Failed} não puderam ser restaurados.\n" : ""),
                    "Bidu Care — restauração", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowFriendlyError("Não consegui restaurar da quarentena. Nada foi sobrescrito.", ex);
        }
        finally
        {
            _cleanBusy = false;
            RefreshHistory();
        }
    }

    private async Task DeleteQuarantineAsync(IReadOnlyList<CleanupEngine.Manifest> operations)
    {
        if (_cleanBusy || operations.Count == 0) return;
        long bytes = operations.Sum(m => m.StoredBytes);
        var answer = MessageBox.Show(
            $"Apagar de vez {SystemInfo.Fmt(bytes)} da quarentena?\n\n" +
            "Depois disso não dá mais pra desfazer essa limpeza.",
            "Bidu Care — apagar quarentena",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        _cleanBusy = true;
        try
        {
            long deleted = await Task.Run(() =>
                operations.Sum(m => _engine.DeleteQuarantineOperation(m.Id)));
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "quarentena",
                Title = "Quarentena apagada",
                Detail = $"{SystemInfo.Fmt(deleted)} apagados de vez",
                Bytes = deleted,
            });
            StatusLeft.Text = $"Quarentena apagada: {SystemInfo.Fmt(deleted)}";
        }
        catch (Exception ex)
        {
            ShowFriendlyError("Não consegui apagar a quarentena.", ex);
        }
        finally
        {
            _cleanBusy = false;
            RefreshHistory();
        }
    }

    private async void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var manifest in _engine.ListQuarantine())
            await RestoreOperationAsync(manifest.Id);
    }

    private async void DeleteExpired_Click(object sender, RoutedEventArgs e) =>
        await DeleteQuarantineAsync(_engine.ListQuarantine().Where(m => m.Expired).ToList());

    private async void DeleteAllQuarantine_Click(object sender, RoutedEventArgs e) =>
        await DeleteQuarantineAsync(_engine.ListQuarantine());

    private void ShowFriendlyError(string message, Exception ex)
    {
        App.Log($"ERRO: {message} {ex}");
        string detail = ex.Message;
        // Nunca mostrar erro cru em inglês do Windows.
        if (ex is UnauthorizedAccessException ||
            detail.Contains("Access to the path", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("is denied", StringComparison.OrdinalIgnoreCase))
            detail = "Acesso negado a algum arquivo. Fecha o programa que " +
                     "possa estar usando ele e tenta de novo; se continuar, " +
                     "abre o Bidu Care como administrador.";
        else if (ex is System.IO.IOException &&
                 detail.Contains("being used by another process",
                     StringComparison.OrdinalIgnoreCase))
            detail = "Algum arquivo está em uso por outro programa. " +
                     "Fecha ele e tenta de novo.";
        MessageBox.Show($"{message}\n\nDetalhe: {detail}",
            "Bidu Care — erro", MessageBoxButton.OK, MessageBoxImage.Error);
    }


    // ---------------- Inicialização (marco 3) ----------------
    private async Task LoadStartupAsync()
    {
        StartupSubtitle.Text = "Lendo o que abre com o Windows…";
        var result = await Task.Run(StartupEngine.ListItems);
        StartupPanel.Children.Clear();
        if (!result.Ok || result.Items.Count == 0)
        {
            StartupSubtitle.Text = "Não foi possível ler a inicialização neste PC.";
            StartupPanel.Children.Add(new TextBlock
            {
                Text = "Nada foi alterado. Tenta fechar e abrir o Bidu Care de novo.",
                Foreground = MutedBrush, Margin = new Thickness(20, 18, 20, 18)
            });
            return;
        }
        int active = result.Items.Count(i => i.Enabled);
        int high = result.Items.Count(i => i.Enabled && i.Impact == "Alto");
        StartupSubtitle.Text =
            $"{active} programa(s) abrem com o Windows" +
            (high > 0 ? $" · {high} de alto impacto" : "") +
            $" · {result.Items.Count} no total";
        bool needsAdmin = result.Items.Any(i => !i.Protected && (i.RequiresAdmin || i.IsTask));
        AdminButton.Visibility = needsAdmin && !_elevated
            ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in result.Items)
            StartupPanel.Children.Add(StartupRow(item));
        StatusLeft.Text = _elevated
            ? "Modo administrador: itens do sistema podem ser alterados"
            : "Itens do sistema pedem administrador pra alterar";
    }

    private Border StartupRow(StartupEngine.Item item)
    {
        var grid = new Grid { Margin = new Thickness(20, 13, 20, 13) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        texts.Children.Add(new TextBlock
        {
            Text = item.Name, FontSize = 15.5, FontWeight = FontWeights.SemiBold,
            Foreground = item.Enabled ? TextBrush : MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        string detail = item.Protected && item.ProtectionLabel != null
            ? $"🔒 {item.ProtectionLabel} · {item.Detail}"
            : item.Detail;
        texts.Children.Add(new TextBlock
        {
            Text = detail, Foreground = item.Protected ? Accent : MutedBrush,
            FontSize = 12.5, Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = item.Detail
        });
        grid.Children.Add(texts);

        var (badgeBg, badgeFg) = item.Impact switch
        {
            "Alto" => ("WarnBg", WarnBrush),
            "Médio" => ("Surface2", TextBrush),
            "Baixo" => ("OkBg", OkBrush),
            _ => ("Surface2", MutedBrush)
        };
        var badge = new Border
        {
            Background = ThemeManager.Brush(badgeBg),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 4, 12, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = item.Impact, Foreground = badgeFg, FontSize = 13 }
        };
        Grid.SetColumn(badge, 1);
        grid.Children.Add(badge);

        var origin = new TextBlock
        {
            Text = item.Origin, Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0)
        };
        Grid.SetColumn(origin, 2);
        grid.Children.Add(origin);

        var state = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var toggle = new CheckBox
        {
            Style = (Style)FindResource("ToggleSwitch"),
            IsChecked = item.Enabled,
            IsEnabled = item.CanToggle(_elevated),
            HorizontalAlignment = HorizontalAlignment.Right,
            ToolTip = item.Protected
                ? "Protegido: o Bidu Care não altera este item."
                : item.RequiresAdmin && !_elevated
                        ? "Requer administrador pra alterar."
                        : item.Enabled ? "Desativar na inicialização" : "Ativar na inicialização"
        };
        toggle.Click += async (_, _) => await ToggleStartupAsync(item, toggle);
        state.Children.Add(toggle);
        string? stateNote = item.Protected ? "🔒 protegido"
            : item.RequiresAdmin && !_elevated ? "🔒 administrador"
            : item.IsTask ? "tarefa agendada"
            : null;
        if (stateNote != null)
            state.Children.Add(new TextBlock
            {
                Text = stateNote, Foreground = MutedBrush, FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 3, 0, 0)
            });
        Grid.SetColumn(state, 3);
        grid.Children.Add(state);

        return new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
    }

    private async Task ToggleStartupAsync(StartupEngine.Item item, CheckBox toggle)
    {
        if (_startupBusy) { toggle.IsChecked = item.Enabled; return; }
        bool newState = toggle.IsChecked == true;
        if (newState == item.Enabled) return;
        _startupBusy = true;
        toggle.IsEnabled = false;
        try
        {
            await Task.Run(() => StartupEngine.SetEnabled(item, newState));
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "inicializacao",
                Title = newState
                    ? $"{item.Name} ativado na inicialização"
                    : $"{item.Name} desativado na inicialização",
                Detail = "Vale no próximo login · desativar não desinstala",
                StartupSource = item.Source.ToString(),
                StartupValueName = item.ValueName,
                StartupPreviousEnabled = item.Enabled,
            });
            StatusLeft.Text = newState
                ? $"{item.Name} vai abrir com o Windows no próximo login"
                : $"{item.Name} não vai abrir com o Windows no próximo login";
            await LoadStartupAsync();
        }
        catch (Exception ex)
        {
            toggle.IsChecked = item.Enabled;
            ShowFriendlyError(
                $"Não consegui {(newState ? "ativar" : "desativar")} {item.Name} na inicialização. " +
                "Nada foi alterado.", ex);
        }
        finally { _startupBusy = false; }
    }

    private async Task UndoStartupAsync(CleanupEngine.HistoryEntry entry)
    {
        if (_startupBusy) return;
        if (!Enum.TryParse<StartupEngine.SourceKind>(entry.StartupSource, out var source) ||
            entry.StartupValueName == null || entry.StartupPreviousEnabled == null)
            return;
        bool restore = entry.StartupPreviousEnabled.Value;
        _startupBusy = true;
        try
        {
            await Task.Run(() =>
                StartupEngine.SetEnabledRaw(source, entry.StartupValueName, restore));
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "inicializacao",
                Title = "Mudança de inicialização desfeita",
                Detail = entry.Title + " · revertido",
                UndoOfId = entry.Id,
            });
            StatusLeft.Text = "Mudança de inicialização desfeita";
        }
        catch (Exception ex)
        {
            ShowFriendlyError(
                "Não consegui desfazer essa mudança de inicialização. " +
                "Se o item for do sistema, abre o Bidu Care como administrador e tenta de novo.", ex);
        }
        finally
        {
            _startupBusy = false;
            RefreshHistory();
        }
    }

    private void AdminRestart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe == null) throw new InvalidOperationException("Executável não localizado.");
            var info = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
            };
            System.Diagnostics.Process.Start(info);
            Close();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            StatusLeft.Text = "Elevação cancelada: continua em modo normal";
        }
        catch (Exception ex)
        {
            ShowFriendlyError("Não consegui reiniciar como administrador.", ex);
        }
    }

    // ---------------- Desinstalador (marco 4) ----------------
    private List<UninstallerEngine.ProgramInfo> _programs = new();
    private UninstallerEngine.ProgramInfo? _selectedProgram;
    private List<UninstallerEngine.Leftover> _leftovers = new();
    // Sobras são do programa recém-desinstalado e de mais ninguém.
    // (v1.2.4: sem este vínculo, ao sumir da lista o programa
    // desinstalado era substituído pelo primeiro da lista e as sobras
    // apareciam sob o nome dele — caso real da pasta de 53 GB.)
    private UninstallerEngine.ProgramInfo? _leftoversProgram;

    private static bool SameProgram(UninstallerEngine.ProgramInfo? a,
                                    UninstallerEngine.ProgramInfo? b) =>
        a != null && b != null &&
        ((a.KeyPath.Length > 0 && a.KeyPath == b.KeyPath && a.Hive == b.Hive) ||
         (a.Name == b.Name && a.UninstallString == b.UninstallString));
    private readonly Dictionary<UninstallerEngine.Leftover, CheckBox> _leftoverChecks = new();
    private bool _uninstallBusy;
    private bool _restorePointChecked = true;

    private async Task LoadProgramsAsync()
    {
        UninstallSubtitle.Text = "Lendo programas instalados…";
        _programs = await Task.Run(UninstallerEngine.ListPrograms);
        UninstallAdminButton.Visibility = !_elevated ? Visibility.Visible : Visibility.Collapsed;
        RefreshProgramList();
        StatusLeft.Text = _elevated
            ? "Modo administrador: desinstalação e sobras do sistema liberadas"
            : "Programas do sistema pedem administrador pra desinstalar";
    }

    private List<UninstallerEngine.ProgramInfo> VisiblePrograms()
    {
        string search = ProgramSearch.Text.Trim();
        bool showSystem = ShowSystemComponents.IsChecked == true;
        var list = _programs
            .Where(p => showSystem || !p.IsSystemComponent)
            .Where(p => search.Length == 0 ||
                        p.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        p.Publisher.Contains(search, StringComparison.OrdinalIgnoreCase));
        list = ProgramSort.SelectedIndex switch
        {
            1 => list.OrderByDescending(p => p.EstimatedSizeBytes)
                     .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            2 => list.OrderByDescending(p => p.InstallDate)
                     .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            _ => list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
        };
        return list.ToList();
    }

    private void RefreshProgramList()
    {
        var visible = VisiblePrograms();
        int total = _programs.Count(p => !p.IsSystemComponent);
        UninstallSubtitle.Text =
            $"{SystemInfo.Num(visible.Count)} programa(s) na lista · {SystemInfo.Num(total)} instalados no total";
        ProgramsPanel.Children.Clear();
        if (visible.Count == 0)
        {
            ProgramsPanel.Children.Add(new TextBlock
            {
                Text = "Nenhum programa encontrado com esse filtro.",
                Foreground = MutedBrush, Margin = new Thickness(20, 18, 20, 18)
            });
        }
        foreach (var program in visible)
            ProgramsPanel.Children.Add(ProgramRow(program));
        if (_leftoversProgram != null && _leftovers.Count > 0)
        {
            // Detalhe continua no programa desinstalado (que já não está
            // na lista), nunca no primeiro programa visível.
            _selectedProgram = _leftoversProgram;
        }
        else if (_selectedProgram == null ||
            visible.All(p => p.KeyPath != _selectedProgram.KeyPath))
        {
            _selectedProgram = visible.FirstOrDefault();
        }
        BuildProgramDetail();
    }

    private Border ProgramRow(UninstallerEngine.ProgramInfo program)
    {
        bool selected = _selectedProgram?.KeyPath == program.KeyPath &&
                        _selectedProgram?.Hive == program.Hive;
        var grid = new Grid { Margin = new Thickness(20, 10, 20, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });

        var nameTexts = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        nameTexts.Children.Add(new TextBlock
        {
            Text = program.Name, FontSize = 15,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = program.IsSystemComponent ? MutedBrush : TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = program.Name
        });
        if (program.Version.Length > 0)
            nameTexts.Children.Add(new TextBlock
            {
                Text = "versão " + program.Version, Foreground = MutedBrush,
                FontSize = 12, Margin = new Thickness(0, 1, 0, 0)
            });
        grid.Children.Add(nameTexts);

        var publisher = new TextBlock
        {
            Text = program.Publisher.Length > 0 ? program.Publisher : "—",
            Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = program.Publisher,
            Margin = new Thickness(0, 0, 10, 0)
        };
        Grid.SetColumn(publisher, 1);
        grid.Children.Add(publisher);

        var size = new TextBlock
        {
            Text = program.EstimatedSizeBytes > 0
                ? SystemInfo.Fmt(program.EstimatedSizeBytes) : "—",
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right
        };
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);

        var date = new TextBlock
        {
            Text = program.InstallDate.Length > 0 ? program.InstallDate : "—",
            Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right
        };
        Grid.SetColumn(date, 3);
        grid.Children.Add(date);

        var row = new Border
        {
            Child = grid,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = selected
                ? ThemeManager.Brush("Selected")
                : Brushes.Transparent,
            Cursor = Cursors.Hand
        };
        row.MouseLeftButtonDown += (_, _) =>
        {
            _selectedProgram = program;
            _leftovers = new();
            _leftoversProgram = null;
            RefreshProgramList();
        };
        return row;
    }

    private void ProgramSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded && _programs.Count > 0) RefreshProgramList();
    }

    private void ProgramSort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _programs.Count > 0) RefreshProgramList();
    }

    private void ShowSystemComponents_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && _programs.Count > 0) RefreshProgramList();
    }

    private TextBlock DetailLabel(string text) => new()
    {
        Text = text, Foreground = MutedBrush, FontSize = 12.5,
        Margin = new Thickness(0, 12, 0, 2)
    };

    private TextBlock DetailValue(string text) => new()
    {
        Text = text.Length > 0 ? text : "—", TextWrapping = TextWrapping.Wrap,
        FontSize = 14
    };

    private void BuildProgramDetail()
    {
        ProgramDetailPanel.Children.Clear();
        _leftoverChecks.Clear();
        var program = _selectedProgram;
        if (program == null)
        {
            ProgramDetailPanel.Children.Add(new TextBlock
            {
                Text = "Seleciona um programa na lista pra ver os detalhes.",
                Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        ProgramDetailPanel.Children.Add(new TextBlock
        {
            Text = program.Name, FontSize = 20, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (program.Publisher.Length > 0)
            ProgramDetailPanel.Children.Add(new TextBlock
            {
                Text = program.Publisher, Foreground = MutedBrush,
                Margin = new Thickness(0, 3, 0, 0)
            });

        ProgramDetailPanel.Children.Add(DetailLabel("Versão"));
        ProgramDetailPanel.Children.Add(DetailValue(program.Version));
        ProgramDetailPanel.Children.Add(DetailLabel("Tamanho estimado"));
        ProgramDetailPanel.Children.Add(DetailValue(
            program.EstimatedSizeBytes > 0
                ? SystemInfo.Fmt(program.EstimatedSizeBytes) : ""));
        ProgramDetailPanel.Children.Add(DetailLabel("Instalado em"));
        ProgramDetailPanel.Children.Add(DetailValue(program.InstallDate));
        ProgramDetailPanel.Children.Add(DetailLabel("Pasta de instalação"));
        ProgramDetailPanel.Children.Add(DetailValue(program.InstallLocation));
        ProgramDetailPanel.Children.Add(DetailLabel("Comando de desinstalação"));
        ProgramDetailPanel.Children.Add(DetailValue(program.UninstallString));

        if (_leftovers.Count > 0 && SameProgram(_leftoversProgram, program))
        {
            BuildLeftoversSection(program);
            return;
        }

        var restoreToggle = new CheckBox
        {
            Style = (Style)FindResource("ToggleSwitch"),
            IsChecked = _restorePointChecked,
            VerticalAlignment = VerticalAlignment.Center
        };
        restoreToggle.Checked += (_, _) => _restorePointChecked = true;
        restoreToggle.Unchecked += (_, _) => _restorePointChecked = false;
        var restoreRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(0, 22, 0, 0)
        };
        restoreRow.Children.Add(restoreToggle);
        restoreRow.Children.Add(new TextBlock
        {
            Text = "Criar ponto de restauração antes",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0), FontSize = 14.5
        });
        ProgramDetailPanel.Children.Add(restoreRow);
        ProgramDetailPanel.Children.Add(new TextBlock
        {
            Text = "Depois do desinstalador oficial, o Bidu Care caça as sobras " +
                   "(pastas, atalhos, inicialização, tarefas, serviços e registro) " +
                   "e mostra tudo pra tu revisares antes de apagar qualquer coisa.",
            Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0), LineHeight = 20
        });

        bool needsAdmin = program.RequiresAdmin && !_elevated;
        if (needsAdmin)
            ProgramDetailPanel.Children.Add(new TextBlock
            {
                Text = "🔒 Este programa é do sistema: desinstalar pede administrador. " +
                       "Usa o botão \"Reiniciar como administrador\" no topo da tela.",
                Foreground = WarnBrush, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 14, 0, 0), LineHeight = 20
            });
        if (program.NoRemove || program.UninstallString.Length == 0)
            ProgramDetailPanel.Children.Add(new TextBlock
            {
                Text = "Este item não oferece desinstalação pelo registro do Windows.",
                Foreground = WarnBrush, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 14, 0, 0)
            });

        var uninstallButton = new Button
        {
            Content = "Desinstalar",
            Style = (Style)FindResource("DangerButton"),
            Margin = new Thickness(0, 20, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = !_uninstallBusy && !needsAdmin &&
                        !program.NoRemove && program.UninstallString.Length > 0
        };
        uninstallButton.Click += async (_, _) => await UninstallSelectedAsync(program);
        ProgramDetailPanel.Children.Add(uninstallButton);
    }

    private void ShowUninstallBanner(string text, bool warning)
    {
        UninstallBanner.Background = ThemeManager.Brush(warning ? "BannerBg" : "OkBg");
        UninstallBanner.BorderBrush = ThemeManager.Brush(warning ? "BannerBorder" : "OkBorder");
        UninstallBannerText.Foreground = ThemeManager.Brush(warning ? "BannerText" : "OkText");
        UninstallBannerText.Text = text;
        UninstallBanner.Visibility = Visibility.Visible;
    }

    private async Task UninstallSelectedAsync(UninstallerEngine.ProgramInfo program)
    {
        if (_uninstallBusy) return;
        var answer = MessageBox.Show(
            $"Desinstalar {program.Name}?\n\n" +
            "Vai abrir o desinstalador oficial do programa — é ele quem remove, " +
            "com a interface dele. Depois que ele fechar e a remoção for " +
            "confirmada, o Bidu Care procura as sobras e mostra tudo antes " +
            "de apagar qualquer coisa.\n\n" +
            (_restorePointChecked
                ? "Um ponto de restauração será criado antes."
                : "Sem ponto de restauração (toggle desligado)."),
            "Bidu Care — confirmar desinstalação",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        _uninstallBusy = true;
        BuildProgramDetail();
        try
        {
            if (_restorePointChecked)
            {
                StatusLeft.Text = "Criando ponto de restauração…";
                var (ok, message) = await Task.Run(() =>
                    UninstallerEngine.CreateRestorePoint(
                        $"Bidu Care: antes de desinstalar {program.Name}"));
                if (!ok)
                {
                    var proceed = MessageBox.Show(
                        message + "\n\nQuer continuar a desinstalação mesmo assim, " +
                        "sem ponto de restauração? As sobras ainda vão pra " +
                        "quarentena com Desfazer.",
                        "Bidu Care — ponto de restauração",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning,
                        MessageBoxResult.No);
                    if (proceed != MessageBoxResult.Yes)
                    {
                        StatusLeft.Text = "Desinstalação cancelada: nada foi alterado";
                        return;
                    }
                }
            }

            StatusLeft.Text = $"Desinstalador de {program.Name} aberto — segue as telas dele";
            var outcome = await UninstallerEngine.RunOfficialUninstallerAsync(
                program, CancellationToken.None);
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "desinstalacao",
                Title = outcome.EntryGone
                    ? $"{program.Name} desinstalado"
                    : $"Tentativa de desinstalar {program.Name}",
                Detail = outcome.Message,
            });
            ShowUninstallBanner(
                (outcome.EntryGone && !outcome.RebootRequired ? "✓ " : "⚠ ") +
                outcome.Message,
                warning: !outcome.EntryGone || outcome.RebootRequired);
            StatusLeft.Text = outcome.Message;

            _programs = await Task.Run(UninstallerEngine.ListPrograms);
            if (outcome.EntryGone && !outcome.RebootRequired)
            {
                StatusLeft.Text = $"Procurando sobras de {program.Name}…";
                _leftovers = await Task.Run(() =>
                    UninstallerEngine.ScanLeftovers(program));
                _leftoversProgram = _leftovers.Count > 0 ? program : null;
                _selectedProgram = program;
                RefreshProgramList();
                if (_leftovers.Count == 0)
                    ShowUninstallBanner(
                        $"✓ {program.Name} desinstalado e nenhuma sobra encontrada. " +
                        "Limpo de verdade.", warning: false);
            }
            else
            {
                _leftovers = new();
                _leftoversProgram = null;
                RefreshProgramList();
            }
        }
        catch (Exception ex)
        {
            ShowFriendlyError(
                "Algo falhou durante a desinstalação. Confere no Histórico o que foi registrado.",
                ex);
        }
        finally
        {
            _uninstallBusy = false;
            BuildProgramDetail();
        }
    }

    private void BuildLeftoversSection(UninstallerEngine.ProgramInfo program)
    {
        ProgramDetailPanel.Children.Add(new Border
        {
            BorderBrush = LineBrush, BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 20, 0, 14)
        });
        long totalBytes = _leftovers.Sum(l => l.SizeBytes);
        ProgramDetailPanel.Children.Add(new TextBlock
        {
            Text = $"Sobras encontradas ({SystemInfo.Num(_leftovers.Count)})",
            FontSize = 17, FontWeight = FontWeights.SemiBold
        });
        ProgramDetailPanel.Children.Add(new TextBlock
        {
            Text = "Só o que é deste programa, com prévia item a item. " +
                   "Item gigante ou pasta de instalação vem desmarcado e pede " +
                   "confirmação extra. Arquivos e pastas vão pra " +
                   "quarentena; registro tem backup .reg antes de apagar. " +
                   $"Total: {SystemInfo.Fmt(totalBytes)}.",
            Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 12), LineHeight = 20
        });

        foreach (var leftover in _leftovers)
            ProgramDetailPanel.Children.Add(LeftoverRow(leftover));

        var removeButton = new Button
        {
            Content = "Remover sobras marcadas",
            Style = (Style)FindResource("DangerButton"),
            Margin = new Thickness(0, 18, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = !_uninstallBusy
        };
        removeButton.Click += async (_, _) => await RemoveLeftoversAsync(program);
        ProgramDetailPanel.Children.Add(removeButton);

        var keepButton = new Button
        {
            Content = "Manter sobras",
            Style = (Style)FindResource("SecondaryButton"),
            Margin = new Thickness(0, 10, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        keepButton.Click += (_, _) =>
        {
            _leftovers = new();
            _leftoversProgram = null;
            RefreshProgramList();
            StatusLeft.Text = "Sobras mantidas: nada foi apagado";
        };
        ProgramDetailPanel.Children.Add(keepButton);
    }

    private Border LeftoverRow(UninstallerEngine.Leftover leftover)
    {
        bool blockedByAdmin = leftover.RequiresAdmin && !_elevated;
        var check = new CheckBox
        {
            IsChecked = leftover.DefaultChecked && !blockedByAdmin,
            IsEnabled = !blockedByAdmin && !_uninstallBusy,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };
        _leftoverChecks[leftover] = check;

        var texts = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = leftover.Title, FontSize = 14.5, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        var badge = new Border
        {
            Background = leftover.Confidence ==
                UninstallerEngine.Confidence.Alta
                ? ThemeManager.Brush("OkBg")
                : ThemeManager.Brush("WarnBg"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = leftover.Confidence == UninstallerEngine.Confidence.Alta
                    ? "confiança alta" : "confiança média",
                FontSize = 11.5,
                Foreground = leftover.Confidence == UninstallerEngine.Confidence.Alta
                    ? OkBrush : WarnBrush
            }
        };
        titleRow.Children.Add(badge);
        texts.Children.Add(titleRow);
        texts.Children.Add(new TextBlock
        {
            Text = leftover.Detail +
                   (leftover.SizeBytes > 0
                       ? $" · {SystemInfo.Fmt(leftover.SizeBytes)}" : ""),
            Foreground = MutedBrush, FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
            ToolTip = leftover.Detail
        });
        if (leftover.Warning != null)
            texts.Children.Add(new TextBlock
            {
                Text = "⚠ " + leftover.Warning, Foreground = WarnBrush,
                FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
        if (blockedByAdmin)
            texts.Children.Add(new TextBlock
            {
                Text = "🔒 Requer administrador pra remover.",
                Foreground = MutedBrush, FontSize = 12.5,
                Margin = new Thickness(0, 3, 0, 0)
            });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(check);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        return new Border
        {
            Child = grid,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(2, 10, 2, 10)
        };
    }

    private async Task RemoveLeftoversAsync(UninstallerEngine.ProgramInfo program)
    {
        if (_uninstallBusy) return;
        if (!SameProgram(_leftoversProgram, program))
        {
            // Sobras de outro programa nunca são removidas sob este nome.
            _leftovers = new();
            _leftoversProgram = null;
            RefreshProgramList();
            StatusLeft.Text = "Sobras descartadas: não eram deste programa";
            return;
        }
        var selected = _leftovers
            .Where(l => _leftoverChecks.TryGetValue(l, out var check) &&
                        check.IsChecked == true)
            .ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Nenhuma sobra marcada. Nada foi apagado.",
                "Bidu Care — sobras", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool hasService = selected.Any(
            l => l.Kind == UninstallerEngine.LeftoverKind.Servico);
        string list = string.Join("\n", selected.Select(l =>
            $"• {l.Title}" + (l.SizeBytes > 0 ? $" ({SystemInfo.Fmt(l.SizeBytes)})" : "")));
        var answer = MessageBox.Show(
            $"Remover {SystemInfo.Num(selected.Count)} sobra(s) de {program.Name}?\n\n" +
            list + "\n\nArquivos e pastas vão pra quarentena (7 dias pra desfazer). " +
            "Chaves de registro são exportadas pra backup .reg antes de apagar." +
            (hasService
                ? "\n\n⚠ Inclui serviço do Windows: ele será removido de verdade " +
                  "(o backup .reg permite restaurar a chave)."
                : ""),
            "Bidu Care — confirmar remoção de sobras",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        var extra = selected.Where(l => l.RequiresExtraConfirmation).ToList();
        if (extra.Count > 0)
        {
            string extraList = string.Join("\n\n", extra.Select(l =>
                $"• {l.Detail}\n  {SystemInfo.Fmt(l.SizeBytes)}" +
                (l.IsInstallFolder ? " · pasta de instalação inteira" : " · item gigante")));
            var extraAnswer = MessageBox.Show(
                "Confirmação extra — estes itens são grandes demais pra " +
                "passar batido:\n\n" + extraList +
                "\n\nConfere o caminho inteiro: é mesmo sobra de " +
                $"{program.Name}? Eles vão pra quarentena (7 dias pra desfazer).",
                "Bidu Care — confirmação extra de sobras",
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (extraAnswer != MessageBoxResult.Yes) return;
        }

        _uninstallBusy = true;
        StatusLeft.Text = $"Removendo sobras de {program.Name}…";
        try
        {
            var result = await Task.Run(() => UninstallerEngine.RemoveLeftovers(
                _engine, program, selected, CancellationToken.None));
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "sobras",
                Title = $"Sobras de {program.Name} removidas",
                Detail = $"{SystemInfo.Num(result.Removed)} item(ns) · " +
                         $"{SystemInfo.Fmt(result.Bytes)} · quarentena com Desfazer" +
                         (result.Failed > 0
                             ? $" · {SystemInfo.Num(result.Failed)} falharam" : ""),
                OperationId = result.OperationId,
                Bytes = result.Bytes,
            });
            _leftovers = await Task.Run(() =>
                UninstallerEngine.ScanLeftovers(program));
            _leftoversProgram = _leftovers.Count > 0 ? program : null;
            ShowUninstallBanner(
                result.Failed == 0
                    ? $"✓ {SystemInfo.Num(result.Removed)} sobra(s) removidas e guardadas " +
                      "na quarentena por 7 dias. Dá pra desfazer no Histórico."
                    : $"⚠ {SystemInfo.Num(result.Removed)} removidas, " +
                      $"{SystemInfo.Num(result.Failed)} falharam:\n" +
                      string.Join("\n", result.Failures),
                warning: result.Failed > 0);
            StatusLeft.Text = "Sobras processadas · Desfazer no Histórico";
            RefreshProgramList();
        }
        catch (Exception ex)
        {
            ShowFriendlyError(
                "A remoção de sobras parou no meio. O que já foi removido está " +
                "na quarentena com manifesto.", ex);
        }
        finally
        {
            _uninstallBusy = false;
            BuildProgramDetail();
        }
    }

    // ---------------- Configurações ----------------
    private void BuildConfigRows()
    {
        AddToggleRow(ConfigToggles, "Enviar limpezas pra quarentena",
            "A escolha fica na tela Limpeza", true);
        AddToggleRow(ConfigToggles, "Criar ponto de restauração ao desinstalar",
            "A escolha fica na tela Desinstalador", true);
        AddToggleRow(ConfigToggles, "Pedir confirmação antes de apagar sobras",
            "Prévia item a item sempre", true);
        AddToggleRow(ConfigToggles, "Proteger tarefas personalizadas de inicialização",
            "Ex.: ExitLag abrindo 45 s após o login", true);
        AddToggleRow(BehaviorToggles, "Abrir na tela Cuidar", "Tela inicial do app", true);
        AddToggleRow(BehaviorToggles, "Animação do botão Analisar",
            "Respeita o reduzir movimento do Windows", true);
        AddToggleRow(BehaviorToggles, "Iniciar com o Windows",
            "O Bidu Care não fica em segundo plano", false);
    }

    private void AddToggleRow(Panel host, string title, string detail, bool on)
    {
        var grid = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var texts = new StackPanel();
        texts.Children.Add(new TextBlock { Text = title, FontSize = 15 });
        texts.Children.Add(new TextBlock
        {
            Text = detail, Foreground = MutedBrush, FontSize = 12.5, Margin = new Thickness(0, 2, 0, 0)
        });
        grid.Children.Add(texts);
        var toggle = new CheckBox
        {
            Style = (Style)FindResource("ToggleSwitch"),
            IsChecked = on,
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);
        host.Children.Add(new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        });
    }

    // ---------------- Drivers (v1.2.0) ----------------
    // Tela segura: leitura + fontes oficiais + backup/ponto. Nada de
    // instalar driver de banco de terceiros.
    private bool _driversLoaded;
    private bool _driversBusy;

    private async Task LoadDriversAsync()
    {
        DriversAdminButton.Visibility =
            _elevated ? Visibility.Collapsed : Visibility.Visible;
        if (_elevated) DriversModeText.Text = "Modo administrador";
        DriversSubtitle.Text = "Lendo dispositivos…";
        var (drivers, verified) = await Task.Run(DriversEngine.ListDrivers);
        _driversLoaded = true;
        DriversPanel.Children.Clear();
        if (!verified || drivers.Count == 0)
        {
            DriversSubtitle.Text =
                "Não consegui ler os dispositivos — estado não verificado.";
            DriversPanel.Children.Add(new TextBlock
            {
                Text = "Nenhum dispositivo lido. Abre o Gerenciador de " +
                       "Dispositivos pra conferir por lá.",
                Foreground = MutedBrush,
                Margin = new Thickness(20, 14, 20, 14),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }
        var now = DateTime.Now;
        int problems = drivers.Count(d => d.HasProblem);
        int old = drivers.Count(d =>
            d.Age(now) == DriversEngine.DriverAge.Old);
        DriversSubtitle.Text =
            $"{drivers.Count} dispositivos · {problems} com problema · " +
            $"{old} com driver antigo (mais de 3 anos)";
        foreach (var driver in drivers)
            DriversPanel.Children.Add(DriverRow(driver, now));
        StatusLeft.Text = problems > 0
            ? $"Drivers: {problems} dispositivo(s) com problema"
            : "Drivers lidos, só leitura";
    }

    private Border DriverRow(DriversEngine.DriverInfo driver, DateTime now)
    {
        var grid = new Grid { Margin = new Thickness(20, 12, 20, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var texts = new StackPanel();
        texts.Children.Add(new TextBlock
        {
            Text = driver.Name,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        var parts = new List<string> { driver.Category };
        string? maker = driver.Provider ?? driver.Manufacturer;
        if (!string.IsNullOrWhiteSpace(maker)) parts.Add(maker);
        parts.Add(driver.Version != null
            ? $"versão {driver.Version}" : "versão não verificada");
        parts.Add(driver.Date.HasValue
            ? $"driver de {driver.Date.Value:dd/MM/yyyy}"
            : "data não verificada");
        texts.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", parts),
            Foreground = MutedBrush,
            FontSize = 12.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        grid.Children.Add(texts);

        var side = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0),
        };
        if (driver.HasProblem)
            side.Children.Add(new TextBlock
            {
                Text = $"⚠ problema (código {driver.ProblemCode})",
                Foreground = ThemeManager.Brush("Danger"),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
        else if (driver.Age(now) == DriversEngine.DriverAge.Old)
            side.Children.Add(new TextBlock
            {
                Text = "● antigo",
                Foreground = WarnBrush,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
        else if (driver.Age(now) == DriversEngine.DriverAge.Unknown)
            side.Children.Add(new TextBlock
            {
                Text = "não verificado",
                Foreground = MutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        // Toda linha tem caminho oficial: site do fabricante,
        // Windows Update (Microsoft/genérico) ou Gerenciador de
        // Dispositivos (fabricante desconhecido).
        var link = new Button
        {
            Content = driver.VendorActionLabel,
            Style = (Style)FindResource("SecondaryButton"),
            Margin = new Thickness(14, 0, 0, 0),
            Tag = driver.VendorActionTarget,
        };
        link.Click += DriversVendor_Click;
        side.Children.Add(link);
        Grid.SetColumn(side, 1);
        grid.Children.Add(side);

        return new Border
        {
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid,
        };
    }

    private void OpenExternal(string target, string failure)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(target)
                {
                    UseShellExecute = true,
                });
        }
        catch (Exception ex)
        {
            ShowFriendlyError(failure, ex);
        }
    }

    private void DriversVendor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
            OpenExternal(url, "Não consegui abrir o site do fabricante.");
    }

    private void DriversOptional_Click(object sender, RoutedEventArgs e) =>
        OpenExternal("ms-settings:windowsupdate-optionalupdates",
            "Não consegui abrir os drivers opcionais do Windows Update. " +
            "Caminho manual: Configurações → Windows Update → " +
            "Opções avançadas → Atualizações opcionais.");

    private void DriversDeviceManager_Click(object sender, RoutedEventArgs e) =>
        OpenExternal("devmgmt.msc",
            "Não consegui abrir o Gerenciador de Dispositivos.");

    private async void DriversBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_driversBusy) return;
        if (!_elevated)
        {
            DriversStatus.Text =
                "Backup de drivers pede administrador. Usa o botão " +
                "\"Reiniciar como administrador\" e tenta de novo.";
            DriversStatus.Foreground = WarnBrush;
            return;
        }
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Escolhe a pasta do backup de drivers",
        };
        if (dialog.ShowDialog(this) != true) return;
        _driversBusy = true;
        DriversBackupButton.IsEnabled = false;
        DriversBackupButton.Content = "Exportando…";
        DriversStatus.Text =
            "Exportando os drivers instalados com o pnputil oficial… " +
            "pode levar um minuto.";
        DriversStatus.Foreground = MutedBrush;
        try
        {
            var result = await DriversEngine.BackupDriversAsync(
                dialog.FolderName, CancellationToken.None);
            DriversStatus.Text = result.Message;
            DriversStatus.Foreground = result.Ok ? OkBrush : WarnBrush;
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "drivers",
                Title = result.Ok
                    ? "Backup de drivers concluído"
                    : "Backup de drivers não concluiu",
                Detail = result.Message,
            });
            StatusLeft.Text = result.Ok
                ? "Backup de drivers concluído"
                : "Backup de drivers não concluiu";
        }
        finally
        {
            _driversBusy = false;
            DriversBackupButton.IsEnabled = true;
            DriversBackupButton.Content = "Fazer backup dos drivers";
        }
    }

    private async void DriversRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_driversBusy) return;
        _driversBusy = true;
        DriversRestoreButton.IsEnabled = false;
        DriversRestoreButton.Content = "Criando…";
        try
        {
            var (ok, message) = await Task.Run(() =>
                UninstallerEngine.CreateRestorePoint(
                    "Bidu Care — antes de mexer em drivers"));
            DriversStatus.Text = ok
                ? "Ponto de restauração criado. Se um driver novo der " +
                  "problema, dá pra voltar por ele."
                : message + (_elevated
                    ? ""
                    : " Criar ponto pede administrador: usa o botão " +
                      "\"Reiniciar como administrador\".");
            DriversStatus.Foreground = ok ? OkBrush : WarnBrush;
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "drivers",
                Title = ok
                    ? "Ponto de restauração criado (drivers)"
                    : "Ponto de restauração não criado (drivers)",
                Detail = message,
            });
            StatusLeft.Text = ok
                ? "Ponto de restauração criado"
                : "Ponto de restauração não criado";
        }
        finally
        {
            _driversBusy = false;
            DriversRestoreButton.IsEnabled = true;
            DriversRestoreButton.Content = "Criar ponto de restauração";
        }
    }

    // ---------------- Navegação ----------------
    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        switch (button.Name)
        {
            case "NavCuidar": ShowScreen(ScreenCuidar, button); break;
            case "NavPainel":
                ShowScreen(ScreenPainel, button);
                _ = LoadPanelAsync();
                break;
            case "NavConfig": ShowScreen(ScreenConfig, button); break;
            case "NavLimpeza":
                ShowScreen(ScreenLimpeza, button);
                if (_cleanScans.Count == 0) _ = ScanCleanAsync();
                break;
            case "NavHistorico":
                ShowScreen(ScreenHistorico, button);
                RefreshHistory();
                break;
            case "NavInicializacao":
                ShowScreen(ScreenInicializacao, button);
                _ = LoadStartupAsync();
                break;
            case "NavDesinstalador":
                ShowScreen(ScreenDesinstalador, button);
                if (_programs.Count == 0) _ = LoadProgramsAsync();
                break;
            case "NavEspaco":
                ShowScreen(ScreenEspaco, button);
                RefreshDisks();
                break;
            case "NavDrivers":
                ShowScreen(ScreenDrivers, button);
                if (!_driversLoaded) _ = LoadDriversAsync();
                break;
        }
    }

    private void ShowScreen(UIElement screen, Button nav)
    {
        foreach (var s in new UIElement[] { ScreenCuidar, ScreenResultado, ScreenPainel,
                                            ScreenLimpeza, ScreenInicializacao, ScreenDesinstalador, ScreenHistorico,
                                            ScreenEspaco, ScreenDrivers, ScreenConfig })
            s.Visibility = s == screen ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in new[] { NavCuidar, NavPainel, NavLimpeza, NavInicializacao,
                                  NavDesinstalador, NavEspaco, NavDrivers, NavHistorico, NavConfig })
            b.Tag = b == nav ? "selected" : null;
    }
    // ---------------- Atualização automática (v1.2.1) ----------------
    private bool _updateBusy;
    private bool _updateModalShown;

    private static Version CurrentVersion =>
        typeof(MainWindow).Assembly.GetName().Version ?? new Version(1, 2, 1);

    private void AutoUpdateToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoUpdateCheck = AutoUpdateToggle.IsChecked == true;
        try { _settings.Save(); } catch { }
        UpdateStatusText.Text = _settings.AutoUpdateCheck
            ? "Verificação automática ligada."
            : "Verificação automática desligada. Dá pra verificar manualmente.";
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdateAsync(manual: true);

    /// <summary>Consulta a Release mais recente no GitHub. Automática:
    /// silenciosa em erro/sem novidade, modal só com versão nova.
    /// Manual: sempre responde na tela de Configurações.</summary>
    private async Task CheckForUpdateAsync(bool manual)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        if (manual)
        {
            CheckUpdateButton.IsEnabled = false;
            UpdateStatusText.Text = "Verificando no GitHub…";
        }
        try
        {
            if (!manual) await Task.Delay(2500);
            var result = await UpdaterEngine.CheckAsync(CurrentVersion);
            if (result.Outcome == UpdaterEngine.CheckOutcome.UpdateAvailable &&
                result.Release != null)
            {
                if (manual) UpdateStatusText.Text = result.Message;
                if (!_updateModalShown)
                {
                    _updateModalShown = true;
                    ShowUpdateModal(result.Release);
                }
            }
            else if (manual)
            {
                UpdateStatusText.Text = result.Message;
            }
        }
        catch (Exception ex)
        {
            if (manual)
                UpdateStatusText.Text =
                    $"Não consegui verificar agora. Detalhe: {ex.Message}";
        }
        finally
        {
            _updateBusy = false;
            if (manual) CheckUpdateButton.IsEnabled = true;
        }
    }

    private void ShowUpdateModal(UpdaterEngine.ReleaseInfo release)
    {
        var status = new TextBlock
        {
            Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var progress = new ProgressBar
        {
            Height = 8, Minimum = 0, Maximum = 1, Value = 0,
            Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0),
            Foreground = Accent, Background = ThemeManager.Brush("Track"),
            BorderThickness = new Thickness(0)
        };
        var updateButton = new Button
        {
            Content = "Atualizar agora", Padding = new Thickness(20, 10, 20, 10),
            Style = (Style)FindResource("PrimaryButton")
        };
        var laterButton = new Button
        {
            Content = "Depois", Padding = new Thickness(20, 10, 20, 10),
            Margin = new Thickness(12, 0, 0, 0),
            Style = (Style)FindResource("SecondaryButton")
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };
        buttons.Children.Add(updateButton);
        buttons.Children.Add(laterButton);

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition
            { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.Children.Add(new Image
        {
            Source = new System.Windows.Media.Imaging.BitmapImage(
                new Uri("pack://application:,,,/icon-source.png")),
            Width = 56, Height = 56, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        var titles = new StackPanel
        {
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        titles.Children.Add(new TextBlock
        {
            Text = $"Bidu Care v{UpdaterEngine.Format(release.Version)} disponível",
            FontSize = 20, FontWeight = FontWeights.SemiBold,
            Foreground = TextBrush, TextWrapping = TextWrapping.Wrap
        });
        titles.Children.Add(new TextBlock
        {
            Text = $"Tu estás na v{UpdaterEngine.Format(CurrentVersion)}. " +
                   "Atualizar instala por cima e preserva quarentena, " +
                   "histórico e configurações.",
            Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        });
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        var notes = new TextBlock
        {
            Text = UpdaterEngine.SummarizeNotes(release.Notes),
            Foreground = TextBrush, TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        };
        var content = new StackPanel { Margin = new Thickness(26) };
        content.Children.Add(header);
        content.Children.Add(new Border
        {
            Background = ThemeManager.Brush("Surface"),
            BorderBrush = LineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(16),
            Margin = new Thickness(0, 18, 0, 0),
            Child = new ScrollViewer
            {
                MaxHeight = 240, VerticalScrollBarVisibility =
                    ScrollBarVisibility.Auto,
                Content = notes
            }
        });
        content.Children.Add(progress);
        content.Children.Add(status);
        content.Children.Add(buttons);

        // Barra de título própria no tema, igual à janela principal
        // (antes vinha a branca do Windows).
        var closeButton = new Button
        {
            Content = "✕", ToolTip = "Fechar",
            Style = (Style)FindResource("CaptionClose")
        };
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(
            closeButton, true);
        var titleBar = new Border
        {
            Background = ThemeManager.Brush("SidebarBg"),
            BorderBrush = LineBrush, BorderThickness = new Thickness(0, 0, 0, 1),
            Height = 40
        };
        var titleDock = new DockPanel();
        var titleLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        titleLeft.Children.Add(new Image
        {
            Source = new System.Windows.Media.Imaging.BitmapImage(
                new Uri("pack://application:,,,/icon-source.png")),
            Width = 24, Height = 24, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        titleLeft.Children.Add(new TextBlock
        {
            Text = "Atualização do Bidu Care", Foreground = MutedBrush,
            FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0)
        });
        titleDock.Children.Add(titleLeft);
        var titleRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        titleRight.Children.Add(closeButton);
        DockPanel.SetDock(titleRight, Dock.Right);
        titleDock.Children.Add(titleRight);
        titleBar.Child = titleDock;

        var root = new DockPanel();
        DockPanel.SetDock(titleBar, Dock.Top);
        root.Children.Add(titleBar);
        root.Children.Add(content);

        var modal = new Window
        {
            Title = "Atualização do Bidu Care",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            Width = 600, ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.None,
            Background = ThemeManager.Brush("Bg"),
            Foreground = TextBrush,
            FontFamily = new FontFamily("Segoe UI"),
            Content = root,
            ShowInTaskbar = false
        };
        System.Windows.Shell.WindowChrome.SetWindowChrome(modal,
            new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 40,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            });
        closeButton.Click += (_, _) => modal.Close();
        laterButton.Click += (_, _) => modal.Close();
        updateButton.Click += async (_, _) =>
        {
            updateButton.IsEnabled = false;
            laterButton.IsEnabled = false;
            progress.Visibility = Visibility.Visible;
            status.Text = "Baixando o instalador do GitHub…";
            try
            {
                var reporter = new Progress<double>(p =>
                {
                    progress.Value = p;
                    status.Text =
                        $"Baixando o instalador do GitHub… {p:P0}";
                });
                string setup = await UpdaterEngine.DownloadSetupAsync(
                    release, CurrentVersion, reporter);
                status.Text = "Download conferido. Abrindo o instalador " +
                              "e fechando o Bidu Care…";
                _engine.AppendHistory(new CleanupEngine.HistoryEntry
                {
                    Type = "atualizacao",
                    Title = $"Atualização pra v{UpdaterEngine.Format(release.Version)} iniciada",
                    Detail = "Instalador baixado da Release do GitHub e conferido",
                });
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(setup)
                    { UseShellExecute = true });
                modal.Close();
                Close();
            }
            catch (Exception ex)
            {
                progress.Visibility = Visibility.Collapsed;
                status.Text = "Não consegui baixar/conferir o instalador. " +
                              $"Nada foi instalado. Detalhe: {ex.Message}";
                updateButton.IsEnabled = true;
                laterButton.IsEnabled = true;
            }
        };
        modal.ShowDialog();
    }
}
