using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BiduCare;

/// <summary>
/// Tela Espaço (marco 5) e seletor de temas. A varredura do disco é
/// somente leitura, assíncrona e cancelável; duplicados só saem pra
/// quarentena, com confirmação e Desfazer no Histórico.
/// </summary>
public partial class MainWindow
{
    private AppSettings _settings = AppSettings.Load();
    private CancellationTokenSource? _spaceCts;
    private bool _spaceBusy;
    private List<SpaceEngine.DiskInfo> _disks = new();
    private SpaceEngine.DiskInfo? _selectedDisk;
    private string? _spaceScannedRoot;
    private CancellationTokenSource? _dupCts;
    private bool _dupBusy;
    private List<SpaceEngine.DuplicateGroup> _dupGroups = new();
    private readonly List<(CheckBox Check, SpaceEngine.DuplicateFile File)> _dupChecks = new();

    private static readonly (SpaceEngine.Category Category, string Title, string Color)[] CategoryInfo =
    {
        (SpaceEngine.Category.Jogos, "Jogos", "#19C3E6"),
        (SpaceEngine.Category.Videos, "Vídeos", "#2E8FE0"),
        (SpaceEngine.Category.Programas, "Programas", "#1FA8A0"),
        (SpaceEngine.Category.Documentos, "Documentos", "#7FA8C9"),
        (SpaceEngine.Category.Temporarios, "Temporários e caches", "#F5A623"),
        (SpaceEngine.Category.Outros, "Outros", "#54687E"),
    };

    private static Brush HexBrush(string hex) =>
        new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);

    // ---------------- Temas ----------------

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string theme })
            ApplyTheme(theme, save: true);
    }

    private void ApplyTheme(string theme, bool save)
    {
        theme = AppSettings.NormalizeTheme(theme);
        ThemeManager.Apply(theme);
        _settings.Theme = theme;
        if (save)
        {
            try { _settings.Save(); }
            catch (Exception ex) { App.Log($"não salvou tema: {ex.Message}"); }
        }
        // Logo grande em Híbrido/Vibrante; menor no Nativo (desenho igual).
        double scale = theme == AppSettings.ThemeNativo ? 0.72 : 1.0;
        LogoPanel.RenderTransform = new ScaleTransform(scale, scale);
        LogoPanel.Margin = new Thickness(6, 0, 0, theme == AppSettings.ThemeNativo ? 18 : 30);
        foreach (var button in new[] { ThemeHibrido, ThemeVibrante, ThemeNativo })
        {
            button.ApplyTemplate();
            bool active = (string)button.Tag == theme;
            foreach (var border in FindChildren<Border>(button))
            {
                border.BorderBrush = ThemeManager.Brush(active ? "Accent" : "Border");
                border.BorderThickness = new Thickness(active ? 1.5 : 1);
            }
            foreach (var text in FindChildren<TextBlock>(button))
            {
                if (text.Text is "" or "✓ ativo")
                    text.Text = active ? "✓ ativo" : "";
            }
        }
        // Raio dos cards por tema (local, sem mutar Style selado).
        if (IsLoaded && FindResource("Card") is Style cardStyle)
        {
            double radius = theme switch
            {
                AppSettings.ThemeVibrante => 12,
                AppSettings.ThemeNativo => 4,
                _ => 8,
            };
            foreach (var border in FindChildren<Border>(this))
                if (border.Style == cardStyle)
                    border.CornerRadius = new CornerRadius(radius);
        }
        DrawRing();
        if (save) StatusLeft.Text = $"Tema {theme} aplicado e salvo";
    }

    private static IEnumerable<T> FindChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in FindChildren<T>(child)) yield return nested;
        }
    }

    // ---------------- Discos (v1.2.3) ----------------

    /// <summary>Lista todos os discos como cartões clicáveis. Chamado
    /// ao abrir a tela Espaço; relê os discos a cada visita.</summary>
    private void RefreshDisks()
    {
        _disks = SpaceEngine.EnumerateDisks();
        _selectedDisk ??= _disks.FirstOrDefault(d =>
            d.Ready && d.Kind == SpaceEngine.DiskKind.Fixo);
        if (_selectedDisk != null)
            _selectedDisk = _disks.FirstOrDefault(d =>
                d.Root.Equals(_selectedDisk.Root,
                    StringComparison.OrdinalIgnoreCase)) ?? _selectedDisk;
        RenderDiskCards();
        if (_selectedDisk is { Ready: true } sel && !_spaceBusy &&
            _spaceScannedRoot != sel.Root)
        {
            RenderDiskOverview(sel);
            SpaceFreePct.Text += " · clica num disco ou em Analisar disco pra ver por categoria";
        }
    }

    private void RenderDiskCards()
    {
        SpaceDisks.Children.Clear();
        if (_disks.Count == 0)
        {
            SpaceDisks.Children.Add(new TextBlock
            {
                Text = "Não consegui listar os discos deste PC.",
                Foreground = WarnBrush, Margin = new Thickness(0, 0, 0, 12)
            });
            return;
        }
        foreach (var disk in _disks)
        {
            bool selected = _selectedDisk != null &&
                disk.Root.Equals(_selectedDisk.Root,
                    StringComparison.OrdinalIgnoreCase);
            var stack = new StackPanel { Width = 218 };
            stack.Children.Add(new TextBlock
            {
                Text = disk.DisplayName, FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = disk.Ready ? TextBrush : MutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = disk.DisplayName
            });
            stack.Children.Add(new TextBlock
            {
                Text = SpaceEngine.KindLabel(disk.Kind) +
                       (disk.Kind == SpaceEngine.DiskKind.Rede
                           ? " · analisar pode demorar" : ""),
                Foreground = disk.Kind == SpaceEngine.DiskKind.Rede
                    ? WarnBrush : MutedBrush,
                FontSize = 12, Margin = new Thickness(0, 2, 0, 8)
            });
            if (disk.Ready)
            {
                var track = new Grid { Height = 8 };
                track.Children.Add(new Border
                {
                    Background = ThemeManager.Brush("Track"),
                    CornerRadius = new CornerRadius(4)
                });
                var fill = new Border
                {
                    Background = disk.UsedFraction > 0.9 ? WarnBrush : Accent,
                    CornerRadius = new CornerRadius(4),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                track.Children.Add(fill);
                track.SizeChanged += (_, _) =>
                    fill.Width = track.ActualWidth * disk.UsedFraction;
                stack.Children.Add(track);
                stack.Children.Add(new TextBlock
                {
                    Text = $"{SystemInfo.Fmt(disk.Free)} livres de " +
                           $"{SystemInfo.Fmt(disk.Total)}",
                    Foreground = MutedBrush, FontSize = 12.5,
                    Margin = new Thickness(0, 7, 0, 0)
                });
            }
            else
            {
                stack.Children.Add(new TextBlock
                {
                    Text = disk.Error ?? "Sem acesso agora.",
                    Foreground = WarnBrush, FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            var card = new Button
            {
                Content = stack,
                IsEnabled = disk.Ready && !_spaceBusy,
                Margin = new Thickness(0, 0, 12, 12),
                Padding = new Thickness(16, 13, 16, 13),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = ThemeManager.Brush("Surface"),
                Foreground = TextBrush,
                BorderBrush = selected ? Accent : LineBrush,
                BorderThickness = new Thickness(selected ? 1.8 : 1),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = disk.Ready
                    ? $"Analisar {disk.DisplayName}"
                    : "Disco sem acesso agora"
            };
            var captured = disk;
            card.Click += (_, _) => SelectDiskAndScan(captured);
            SpaceDisks.Children.Add(card);
        }
    }

    private void SelectDiskAndScan(SpaceEngine.DiskInfo disk)
    {
        if (_spaceBusy || !disk.Ready) return;
        if (disk.Kind == SpaceEngine.DiskKind.Rede)
        {
            var answer = MessageBox.Show(
                $"{disk.DisplayName} é um disco de rede. Varrer ele pode " +
                "demorar bastante e gerar tráfego na rede.\n\n" +
                "É só leitura, nada é apagado. Analisar mesmo assim?",
                "Bidu Care — disco de rede",
                MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }
        _selectedDisk = disk;
        RenderDiskCards();
        SpaceScan_Click(this, new RoutedEventArgs());
    }

    // ---------------- Varredura do disco ----------------

    private async void SpaceScan_Click(object sender, RoutedEventArgs e)
    {
        if (_spaceBusy) return;
        if (_disks.Count == 0) RefreshDisks();
        var disk = _selectedDisk ?? _disks.FirstOrDefault(d => d.Ready);
        if (disk == null)
        {
            SpaceProgress.Text =
                "Nenhum disco acessível pra analisar agora.";
            return;
        }
        if (disk.Kind == SpaceEngine.DiskKind.Rede &&
            sender is Button)
        {
            // Botão "Analisar disco" com rede selecionada: mesmo aviso
            // do clique no cartão.
            var answer = MessageBox.Show(
                $"{disk.DisplayName} é um disco de rede. Varrer ele pode " +
                "demorar bastante e gerar tráfego na rede.\n\n" +
                "É só leitura, nada é apagado. Analisar mesmo assim?",
                "Bidu Care — disco de rede",
                MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }
        _selectedDisk = disk;
        _spaceBusy = true;
        _spaceCts = new CancellationTokenSource();
        SpaceScanButton.IsEnabled = false;
        SpaceStopButton.Visibility = Visibility.Visible;
        RenderDiskCards();
        RenderDiskOverview(disk);
        SpaceProgress.Text =
            $"Varrendo {disk.DisplayName}… só leitura, nada é apagado.";
        StatusLeft.Text = $"Analisando espaço em {disk.Letter}…";
        var progress = new Progress<SpaceEngine.Progress>(p =>
        {
            SpaceProgress.Text =
                $"{SystemInfo.Num(p.Files)} arquivos · {SystemInfo.Fmt(p.Bytes)} somados · {p.CurrentDir}";
        });
        try
        {
            long total = disk.Total, free = disk.Free;
            string root = disk.Root;
            var result = await Task.Run(() =>
                SpaceEngine.Scan(root, progress, _spaceCts.Token));
            _spaceScannedRoot = root;
            RenderSpace(result, total, free);
            StatusLeft.Text =
                $"Análise de espaço de {disk.Letter} feita hoje às {DateTime.Now:HH:mm}";
            SpaceProgress.Text =
                $"{SystemInfo.Num(result.FileCount)} arquivos varridos em {disk.Letter}" +
                (result.InaccessibleSkipped > 0
                    ? $" · {SystemInfo.Num(result.InaccessibleSkipped)} pastas sem permissão puladas"
                    : "") +
                ". Categorias por localização e extensão; o que não dá pra afirmar fica em Outros.";
            RefreshDisks();
        }
        catch (OperationCanceledException)
        {
            SpaceProgress.Text = "Análise parada. Nada foi alterado.";
            StatusLeft.Text = "Análise de espaço parada";
        }
        catch (Exception ex)
        {
            ShowFriendlyError(
                $"Não consegui analisar {disk.DisplayName}. Nada foi alterado.", ex);
        }
        finally
        {
            _spaceBusy = false;
            SpaceScanButton.IsEnabled = true;
            SpaceStopButton.Visibility = Visibility.Collapsed;
            RenderDiskCards();
        }
    }

    private void SpaceStop_Click(object sender, RoutedEventArgs e) => _spaceCts?.Cancel();

    /// <summary>Rosca do disco (v1.2.3): fatias por categoria + livre,
    /// desenhada em WPF sem biblioteca externa. Centro mostra % livre.</summary>
    private void DrawDonut(IReadOnlyList<(long Bytes, Brush Brush)> segments,
                           long total, long free)
    {
        SpaceDonut.Children.Clear();
        double freePct = total > 0 ? 100.0 * free / total : 0;
        SpaceDonutPct.Text = total > 0 ? $"{freePct:0}%" : "—";
        const double size = 168, thickness = 26;
        double radius = (size - thickness) / 2;
        var center = new Point(size / 2, size / 2);
        // Trilho de fundo.
        SpaceDonut.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = radius * 2, Height = radius * 2,
            Stroke = ThemeManager.Brush("Track"), StrokeThickness = thickness,
            Margin = new Thickness(thickness / 2)
        });
        if (total <= 0) return;
        double angle = -90; // começa no topo
        foreach (var (bytes, brush) in segments)
        {
            if (bytes <= 0) continue;
            double sweep = 360.0 * bytes / total;
            if (sweep >= 359.9) sweep = 359.9;
            double startRad = angle * Math.PI / 180;
            double endRad = (angle + sweep) * Math.PI / 180;
            var start = new Point(center.X + radius * Math.Cos(startRad),
                                  center.Y + radius * Math.Sin(startRad));
            var end = new Point(center.X + radius * Math.Cos(endRad),
                                center.Y + radius * Math.Sin(endRad));
            var figure = new PathFigure { StartPoint = start, IsClosed = false };
            figure.Segments.Add(new ArcSegment(end,
                new Size(radius, radius), 0, sweep > 180,
                SweepDirection.Clockwise, true));
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            SpaceDonut.Children.Add(new System.Windows.Shapes.Path
            {
                Data = geometry, Stroke = brush,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Flat,
                StrokeEndLineCap = PenLineCap.Flat
            });
            angle += sweep;
        }
    }

    /// <summary>Estado visual imediato do disco (antes/durante a
    /// varredura): livre/total, barra usado×livre e rosca simples —
    /// nunca a área vazia de antes.</summary>
    private void RenderDiskOverview(SpaceEngine.DiskInfo disk)
    {
        SpaceDiskName.Text = disk.DisplayName;
        SpaceFreeText.Text = SystemInfo.Fmt(disk.Free);
        SpaceTotalText.Text = $" livres de {SystemInfo.Fmt(disk.Total)}";
        double freePct = disk.Total > 0 ? 100.0 * disk.Free / disk.Total : 0;
        SpaceFreePct.Text = $"{freePct:0}% livre";
        long used = Math.Max(0, disk.Total - disk.Free);
        SpaceBar.Children.Clear();
        SpaceBar.ColumnDefinitions.Clear();
        SpaceLegend.Children.Clear();
        int col = 0;
        void Segment(string title, long bytes, Brush brush)
        {
            if (bytes <= 0) return;
            SpaceBar.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(Math.Max(bytes, disk.Total / 500),
                                         GridUnitType.Star) });
            var seg = new Border { Background = brush };
            Grid.SetColumn(seg, col++);
            SpaceBar.Children.Add(seg);
            var legend = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 22, 6)
            };
            legend.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, Fill = brush,
                VerticalAlignment = VerticalAlignment.Center
            });
            legend.Children.Add(new TextBlock
            {
                Text = $"{title} {SystemInfo.Fmt(bytes)}",
                Foreground = MutedBrush, Margin = new Thickness(7, 0, 0, 0)
            });
            SpaceLegend.Children.Add(legend);
        }
        Segment("Usado", used, Accent);
        Segment("Livre", disk.Free, HexBrush("#8FA3B8"));
        DrawDonut(new[] { (used, Accent), (disk.Free, HexBrush("#8FA3B8")) },
                  disk.Total, disk.Free);
    }

    private void RenderSpace(SpaceEngine.ScanResult result, long total, long free)
    {
        SpaceFreeText.Text = SystemInfo.Fmt(free);
        SpaceTotalText.Text = $" livres de {SystemInfo.Fmt(total)}";
        double freePct = total > 0 ? 100.0 * free / total : 0;
        SpaceFreePct.Text = $"{freePct:0}% livre";

        // Barra segmentada proporcional ao disco inteiro.
        SpaceBar.Children.Clear();
        SpaceBar.ColumnDefinitions.Clear();
        SpaceLegend.Children.Clear();
        int col = 0;
        void Segment(string title, long bytes, Brush brush)
        {
            if (bytes <= 0) return;
            SpaceBar.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(Math.Max(bytes, total / 500), GridUnitType.Star) });
            var seg = new Border { Background = brush };
            Grid.SetColumn(seg, col++);
            SpaceBar.Children.Add(seg);
            var legend = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 22, 6)
            };
            legend.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, Fill = brush,
                VerticalAlignment = VerticalAlignment.Center
            });
            legend.Children.Add(new TextBlock
            {
                Text = $"{title} {SystemInfo.Fmt(bytes)}",
                Foreground = MutedBrush, Margin = new Thickness(7, 0, 0, 0)
            });
            SpaceLegend.Children.Add(legend);
        }
        foreach (var (category, title, color) in CategoryInfo)
            Segment(title, result.ByCategory[category], HexBrush(color));
        Segment("Livre", free, HexBrush("#8FA3B8"));
        var donutSegments = CategoryInfo
            .Select(c => (result.ByCategory[c.Category], HexBrush(c.Color)))
            .Append((free, HexBrush("#8FA3B8"))).ToList();
        DrawDonut(donutSegments, total, free);

        // Por categoria, barra proporcional à maior.
        SpaceCategories.Children.Clear();
        long max = Math.Max(1, result.ByCategory.Values.Max());
        foreach (var (category, title, color) in CategoryInfo)
        {
            long bytes = result.ByCategory[category];
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            grid.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
            var track = new Grid { Height = 9, VerticalAlignment = VerticalAlignment.Center };
            track.Children.Add(new Border
                { Background = ThemeManager.Brush("Border"), CornerRadius = new CornerRadius(4.5) });
            var fill = new Border
            {
                Background = HexBrush(color), CornerRadius = new CornerRadius(4.5),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            track.Children.Add(fill);
            track.SizeChanged += (_, _) =>
                fill.Width = track.ActualWidth * bytes / max;
            Grid.SetColumn(track, 1);
            grid.Children.Add(track);
            var value = new TextBlock
            {
                Text = SystemInfo.Fmt(bytes), TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = category == SpaceEngine.Category.Temporarios && bytes > 0
                    ? WarnBrush : TextBrush
            };
            Grid.SetColumn(value, 2);
            grid.Children.Add(value);
            SpaceCategories.Children.Add(grid);
        }

        // Maiores itens: pastas distintas + maiores arquivos.
        SpaceLargest.Children.Clear();
        void Heading(string text) => SpaceLargest.Children.Add(new TextBlock
        {
            Text = text, Foreground = MutedBrush, FontSize = 12.5,
            Margin = new Thickness(20, 8, 20, 2)
        });
        Heading("Pastas");
        foreach (var item in result.LargestFolders) SpaceLargest.Children.Add(LargestRow(item));
        Heading("Arquivos");
        foreach (var item in result.LargestFiles) SpaceLargest.Children.Add(LargestRow(item));
        if (result.LargestFolders.Count == 0 && result.LargestFiles.Count == 0)
            SpaceLargest.Children.Add(new TextBlock
            {
                Text = "Nada encontrado na varredura.", Foreground = MutedBrush,
                Margin = new Thickness(20, 10, 20, 16)
            });
    }

    private Border LargestRow(SpaceEngine.Item item)
    {
        var grid = new Grid { Margin = new Thickness(20, 10, 20, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var texts = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        texts.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(item.Path.TrimEnd('\\')) is { Length: > 0 } name
                ? name : item.Path,
            FontSize = 15.5, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        texts.Children.Add(new TextBlock
        {
            Text = item.Path, Foreground = MutedBrush, FontSize = 12.5,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = item.Path
        });
        grid.Children.Add(texts);
        var size = new TextBlock
        {
            Text = SystemInfo.Fmt(item.Size), FontSize = 15.5,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0)
        };
        Grid.SetColumn(size, 1);
        grid.Children.Add(size);
        var open = new Button
        {
            Content = "Abrir pasta",
            Style = (Style)FindResource("SecondaryButton"),
            VerticalAlignment = VerticalAlignment.Center
        };
        open.Click += (_, _) => OpenInExplorer(item);
        Grid.SetColumn(open, 2);
        grid.Children.Add(open);
        return new Border
        {
            BorderBrush = LineBrush, BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
    }

    private void OpenInExplorer(SpaceEngine.Item item)
    {
        try
        {
            string args = item.IsDirectory
                ? $"\"{item.Path}\""
                : $"/select,\"{item.Path}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args)
                { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowFriendlyError("Não consegui abrir a pasta no Explorer.", ex);
        }
    }

    // ---------------- Duplicados ----------------

    private async void DupScan_Click(object sender, RoutedEventArgs e)
    {
        if (_dupBusy) return;
        _dupBusy = true;
        _dupCts = new CancellationTokenSource();
        DupScanButton.IsEnabled = false;
        DupStopButton.Visibility = Visibility.Visible;
        DupSummary.Text = "Procurando duplicados nas tuas pastas…";
        var progress = new Progress<SpaceEngine.Progress>(p =>
        {
            DupSummary.Text =
                $"Procurando… {SystemInfo.Num(p.Files)} arquivos grandes conferidos · {p.CurrentDir}";
        });
        try
        {
            var roots = SpaceEngine.DefaultDuplicateRoots();
            var result = await Task.Run(() => SpaceEngine.FindDuplicates(
                roots, SpaceEngine.DuplicateMinBytes, progress, _dupCts.Token));
            _dupGroups = result.Groups;
            long wasted = _dupGroups.Sum(g => g.WastedBytes);
            int copies = _dupGroups.Sum(g => g.Files.Count - 1);
            DupSummary.Text = _dupGroups.Count == 0
                ? $"Nenhum duplicado de 1 MB ou mais nas tuas pastas ({SystemInfo.Num(result.FilesChecked)} arquivos conferidos)."
                : $"{SystemInfo.Fmt(wasted)} em {SystemInfo.Num(copies)} cópias repetidas " +
                  $"({_dupGroups.Count} grupos). A cópia mais antiga fica marcada pra manter.";
            RenderDuplicates();
            StatusLeft.Text = "Busca de duplicados concluída";
        }
        catch (OperationCanceledException)
        {
            DupSummary.Text = "Busca parada. Nada foi alterado.";
        }
        catch (Exception ex)
        {
            ShowFriendlyError("Não consegui procurar duplicados. Nada foi alterado.", ex);
        }
        finally
        {
            _dupBusy = false;
            DupScanButton.IsEnabled = true;
            DupStopButton.Visibility = Visibility.Collapsed;
        }
    }

    private void DupStop_Click(object sender, RoutedEventArgs e) => _dupCts?.Cancel();

    private void RenderDuplicates()
    {
        _dupChecks.Clear();
        DupPanel.Children.Clear();
        DupCard.Visibility = _dupGroups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var group in _dupGroups.Take(100))
        {
            DupPanel.Children.Add(new TextBlock
            {
                Text = $"{Path.GetFileName(group.Files[0].Path)} · " +
                       $"{SystemInfo.Fmt(group.Size)} cada · {group.Files.Count} cópias",
                FontWeight = FontWeights.SemiBold, FontSize = 15,
                Margin = new Thickness(20, 14, 20, 4)
            });
            for (int i = 0; i < group.Files.Count; i++)
            {
                var file = group.Files[i];
                bool keep = i == 0;
                var row = new DockPanel { Margin = new Thickness(20, 3, 20, 3) };
                var check = new CheckBox
                {
                    IsEnabled = !keep,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = keep ? "Cópia mantida" : "Mover esta cópia pra quarentena"
                };
                check.Checked += (_, _) => UpdateDupSummary();
                check.Unchecked += (_, _) => UpdateDupSummary();
                if (!keep) _dupChecks.Add((check, file));
                row.Children.Add(check);
                var texts = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
                texts.Children.Add(new TextBlock
                {
                    Text = file.Path + (keep ? "   ·   manter" : ""),
                    Foreground = keep ? OkBrush : TextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = file.Path
                });
                texts.Children.Add(new TextBlock
                {
                    Text = $"modificado em {file.ModifiedAt:dd/MM/yyyy}",
                    Foreground = MutedBrush, FontSize = 12
                });
                row.Children.Add(texts);
                DupPanel.Children.Add(row);
            }
            DupPanel.Children.Add(new Border
            {
                BorderBrush = LineBrush, BorderThickness = new Thickness(0, 0, 0, 1),
                Margin = new Thickness(0, 8, 0, 0)
            });
        }
        if (_dupGroups.Count > 100)
            DupPanel.Children.Add(new TextBlock
            {
                Text = $"Mostrando os 100 maiores grupos de {_dupGroups.Count}.",
                Foreground = MutedBrush, Margin = new Thickness(20, 12, 20, 12)
            });
        UpdateDupSummary();
    }

    private void UpdateDupSummary()
    {
        var selected = _dupChecks.Where(c => c.Check.IsChecked == true).ToList();
        long bytes = selected.Sum(c => c.File.Size);
        DupSelectedSummary.Text = selected.Count == 0
            ? "Nenhuma cópia marcada. A cópia marcada como manter nunca sai."
            : $"{SystemInfo.Num(selected.Count)} cópias marcadas · {SystemInfo.Fmt(bytes)}. " +
              "Quarentena guarda 7 dias com Desfazer; apagar de vez é irreversível.";
        DupRemoveButton.IsEnabled = selected.Count > 0 && !_dupBusy;
        DupDeleteButton.IsEnabled = selected.Count > 0 && !_dupBusy;
    }

    private void DupSelectExtras_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (check, _) in _dupChecks) check.IsChecked = true;
        UpdateDupSummary();
    }

    private async void DupRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_dupBusy) return;
        var selected = _dupChecks.Where(c => c.Check.IsChecked == true)
                                 .Select(c => c.File).ToList();
        if (selected.Count == 0) return;
        long bytes = selected.Sum(f => f.Size);
        var answer = MessageBox.Show(
            $"Mover {SystemInfo.Num(selected.Count)} cópias duplicadas " +
            $"({SystemInfo.Fmt(bytes)}) pra quarentena?\n\n" +
            "A cópia marcada como manter fica onde está. Dá pra desfazer " +
            "no Histórico por 7 dias.",
            "Bidu Care — duplicados",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        _dupBusy = true;
        DupRemoveButton.IsEnabled = false;
        try
        {
            var roots = SpaceEngine.DefaultDuplicateRoots();
            var result = await Task.Run(() => SpaceEngine.QuarantineDuplicates(
                _engine, roots, selected, CancellationToken.None));
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "duplicados",
                Title = "Duplicados movidos pra quarentena",
                Detail = $"{SystemInfo.Num(result.MovedOrDeleted)} cópias · " +
                         $"{SystemInfo.Fmt(result.BytesFreed)} liberados" +
                         (result.Skipped > 0
                             ? $" · {result.Skipped} puladas (em uso ou fora das pastas)"
                             : ""),
                OperationId = result.OperationId,
                Bytes = result.BytesFreed,
            });
            StatusLeft.Text =
                $"Duplicados na quarentena: {SystemInfo.Fmt(result.BytesFreed)} · Desfazer no Histórico";
            DupSummary.Text =
                $"✓ {SystemInfo.Num(result.MovedOrDeleted)} cópias movidas pra quarentena " +
                $"({SystemInfo.Fmt(result.BytesFreed)}). Desfazer no Histórico.";
            _dupGroups.Clear();
            RenderDuplicates();
        }
        catch (Exception ex)
        {
            ShowFriendlyError(
                "A remoção de duplicados parou no meio. O que já saiu está na quarentena.", ex);
        }
        finally
        {
            _dupBusy = false;
            UpdateDupSummary();
        }
    }

    /// <summary>Apagar duplicados DE VEZ (v1.2.3): confirmação clara
    /// de irreversível, mesmas revalidações, Histórico sem Desfazer.</summary>
    private async void DupDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_dupBusy) return;
        var selected = _dupChecks.Where(c => c.Check.IsChecked == true)
                                 .Select(c => c.File).ToList();
        if (selected.Count == 0) return;
        long bytes = selected.Sum(f => f.Size);
        var answer = MessageBox.Show(
            $"Apagar DE VEZ {SystemInfo.Num(selected.Count)} cópias " +
            $"duplicadas ({SystemInfo.Fmt(bytes)})?\n\n" +
            "Isso NÃO vai pra quarentena e NÃO tem Desfazer. " +
            "A cópia marcada como manter fica onde está.",
            "Bidu Care — apagar duplicados de vez",
            MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        _dupBusy = true;
        DupRemoveButton.IsEnabled = false;
        DupDeleteButton.IsEnabled = false;
        try
        {
            var roots = SpaceEngine.DefaultDuplicateRoots();
            var result = await Task.Run(() => SpaceEngine.DeleteDuplicates(
                roots, selected, CancellationToken.None));
            _engine.AppendHistory(new CleanupEngine.HistoryEntry
            {
                Type = "duplicados",
                Title = "Duplicados apagados de vez",
                Detail = $"{SystemInfo.Num(result.MovedOrDeleted)} cópias · " +
                         $"{SystemInfo.Fmt(result.BytesFreed)} liberados · " +
                         "apagado de vez, sem quarentena e sem Desfazer" +
                         (result.Skipped > 0
                             ? $" · {result.Skipped} puladas (em uso ou fora das pastas)"
                             : ""),
                OperationId = null,
                Bytes = result.BytesFreed,
            });
            StatusLeft.Text =
                $"Duplicados apagados de vez: {SystemInfo.Fmt(result.BytesFreed)}";
            DupSummary.Text =
                $"✓ {SystemInfo.Num(result.MovedOrDeleted)} cópias apagadas de vez " +
                $"({SystemInfo.Fmt(result.BytesFreed)})" +
                (result.Skipped > 0
                    ? $" · {result.Skipped} puladas (em uso ou fora das pastas)."
                    : ".");
            _dupGroups.Clear();
            RenderDuplicates();
        }
        catch (Exception ex)
        {
            ShowFriendlyError(
                "Apagar duplicados parou no meio. O que já foi apagado não volta.", ex);
        }
        finally
        {
            _dupBusy = false;
            UpdateDupSummary();
        }
    }
}
