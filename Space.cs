using System.IO;
using System.Security.Cryptography;

namespace BiduCare;

/// <summary>
/// Motor da tela Espaço (marco 5): varredura somente leitura do disco,
/// classificação honesta por categoria, maiores itens e busca de
/// duplicados por tamanho + hash. Sem dependência de WPF.
///
/// Segurança: a varredura nunca apaga nada e nunca segue reparse
/// points. Duplicados só são procurados nas pastas do usuário e a
/// remoção vai pra quarentena existente (manifesto + Desfazer), com
/// cada caminho revalidado dentro dessas pastas antes de mover.
/// </summary>
public static class SpaceEngine
{
    public enum Category { Jogos, Videos, Programas, Documentos, Temporarios, Outros }

    public sealed record Item(string Path, long Size, bool IsDirectory);

    public sealed record ScanResult(
        Dictionary<Category, long> ByCategory,
        List<Item> LargestFolders,
        List<Item> LargestFiles,
        long ScannedBytes,
        long FileCount,
        int InaccessibleSkipped);

    public sealed record Progress(long Files, long Bytes, string CurrentDir);

    // ---------------- Discos (v1.2.3) ----------------

    public enum DiskKind { Fixo, Removivel, Rede, CdRom, Outro }

    /// <summary>Um disco como aparece na tela Espaço. Ready=false é
    /// estado honesto (sem mídia/sem acesso), nunca número inventado.</summary>
    public sealed record DiskInfo(
        string Root, string Letter, string Label, DiskKind Kind,
        long Total, long Free, bool Ready, string? Error)
    {
        public string DisplayName => Label.Length > 0
            ? $"{Label} ({Letter})" : $"Disco {Letter}";
        public double UsedFraction => Ready && Total > 0
            ? Math.Clamp(1.0 - (double)Free / Total, 0, 1) : 0;
        public bool NeedsWarning => Kind == DiskKind.Rede;
    }

    public static DiskKind KindOf(DriveType type) => type switch
    {
        DriveType.Fixed => DiskKind.Fixo,
        DriveType.Removable => DiskKind.Removivel,
        DriveType.Network => DiskKind.Rede,
        DriveType.CDRom => DiskKind.CdRom,
        _ => DiskKind.Outro,
    };

    public static string KindLabel(DiskKind kind) => kind switch
    {
        DiskKind.Fixo => "Disco fixo",
        DiskKind.Removivel => "Removível",
        DiskKind.Rede => "Rede",
        DiskKind.CdRom => "CD/DVD",
        _ => "Outro",
    };

    /// <summary>Fixos primeiro (C: na frente), depois removíveis, rede
    /// e o resto; dentro do grupo, ordem da letra. Discos sem acesso
    /// vão pro fim do próprio grupo.</summary>
    public static List<DiskInfo> SortDisks(IEnumerable<DiskInfo> disks) =>
        disks.OrderBy(d => d.Kind switch
              {
                  DiskKind.Fixo => 0,
                  DiskKind.Removivel => 1,
                  DiskKind.Rede => 2,
                  DiskKind.CdRom => 3,
                  _ => 4,
              })
             .ThenBy(d => d.Ready ? 0 : 1)
             .ThenBy(d => d.Letter.Equals("C:", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
             .ThenBy(d => d.Letter, StringComparer.OrdinalIgnoreCase)
             .ToList();

    /// <summary>Enumera todos os discos. Cada um é lido isolado: um
    /// disco sem mídia/acesso vira cartão "sem acesso", não trava a
    /// tela nem esconde os outros.</summary>
    public static List<DiskInfo> EnumerateDisks()
    {
        var disks = new List<DiskInfo>();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch { return disks; }
        foreach (var drive in drives)
        {
            string root = drive.Name;
            string letter = root.TrimEnd('\\', '/');
            if (letter.Length == 0) letter = root;
            var kind = DiskKind.Outro;
            try { kind = KindOf(drive.DriveType); } catch { }
            try
            {
                if (!drive.IsReady)
                {
                    disks.Add(new DiskInfo(root, letter, "", kind, 0, 0,
                        false, "Sem acesso agora (sem mídia ou desconectado)."));
                    continue;
                }
                string label = "";
                try { label = drive.VolumeLabel?.Trim() ?? ""; } catch { }
                disks.Add(new DiskInfo(root, letter, label, kind,
                    drive.TotalSize, drive.AvailableFreeSpace, true, null));
            }
            catch (Exception ex)
            {
                disks.Add(new DiskInfo(root, letter, "", kind, 0, 0,
                    false, $"Sem acesso agora ({ex.Message})."));
            }
        }
        return SortDisks(disks);
    }

    private static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".mpg", ".mpeg", ".ts",
    };

    private static readonly HashSet<string> DocExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods",
        ".odp", ".txt", ".md", ".rtf", ".csv", ".epub", ".mobi",
    };

    private static readonly string[] GameSegments =
    {
        "steam", "steamlibrary", "steamapps", "epic games", "gog games", "gog galaxy",
        "riot games", "battle.net", "xboxgames", "xbox games", "origin games",
        "ea games", "ubisoft game launcher", "games", "jogos",
    };

    private static string[] Segments(string path) =>
        path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Classificação por localização/extensão. O que não dá pra
    /// afirmar vai pra Outros — nunca inventar categoria.</summary>
    public static Category Classify(string path)
    {
        string[] seg = Segments(path);
        string ext = Path.GetExtension(path);
        bool Has(params string[] names) =>
            seg.Any(s => names.Any(n => s.Equals(n, StringComparison.OrdinalIgnoreCase)));

        // Temporários e caches primeiro: cache de jogo/navegador é cache.
        if (Has("Temp", "Tmp", "Cache", "Code Cache", "GPUCache", "cache2",
                "INetCache", "$Recycle.Bin", "CrashDumps", "Crashpad") ||
            seg.Any(s => s.Contains("cache", StringComparison.OrdinalIgnoreCase) &&
                         s.Length <= 24))
            return Category.Temporarios;

        if (seg.Any(s => GameSegments.Any(g =>
                s.Equals(g, StringComparison.OrdinalIgnoreCase))))
            return Category.Jogos;

        if (VideoExt.Contains(ext) || Has("Videos", "Vídeos", "Movies", "Filmes"))
            return Category.Videos;

        if (DocExt.Contains(ext) ||
            Has("Documents", "Documentos", "Desktop", "Área de Trabalho"))
            return Category.Documentos;

        if (Has("Program Files", "Program Files (x86)", "WindowsApps") ||
            (Has("AppData") && Has("Programs")))
            return Category.Programas;

        return Category.Outros;
    }

    /// <summary>
    /// Varre a raiz inteira (ex.: C:\) somando por categoria e coletando
    /// maiores pastas/arquivos. Pastas sem permissão são puladas e
    /// contadas; reparse points nunca são seguidos.
    /// </summary>
    public static ScanResult Scan(string root, IProgress<Progress>? progress,
                                  CancellationToken ct)
    {
        var byCategory = Enum.GetValues<Category>().ToDictionary(c => c, _ => 0L);
        var dirSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var largestFiles = new List<Item>();
        long scanned = 0, files = 0;
        int inaccessible = 0;
        long sinceReport = 0;

        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(root));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
            catch { inaccessible++; continue; }
            try
            {
                foreach (var entry in entries)
                {
                    try
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;
                        if (entry is DirectoryInfo sub)
                        {
                            stack.Push(sub.FullName);
                        }
                        else if (entry is FileInfo file)
                        {
                            long size = file.Length;
                            files++;
                            scanned += size;
                            byCategory[Classify(file.FullName)] += size;
                            dirSizes[dir] = dirSizes.GetValueOrDefault(dir) + size;
                            if (size > 0)
                            {
                                largestFiles.Add(new Item(file.FullName, size, false));
                                if (largestFiles.Count > 400)
                                {
                                    largestFiles.Sort((a, b) => b.Size.CompareTo(a.Size));
                                    largestFiles.RemoveRange(200, largestFiles.Count - 200);
                                }
                            }
                            if (++sinceReport >= 4000)
                            {
                                sinceReport = 0;
                                progress?.Report(new Progress(files, scanned, dir));
                            }
                        }
                    }
                    catch { inaccessible++; }
                }
            }
            catch { inaccessible++; }
        }

        // Soma cada pasta em todos os ancestrais.
        var direct = new Dictionary<string, long>(dirSizes, StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, size) in direct)
        {
            string? parent = Path.GetDirectoryName(dir);
            while (parent != null)
            {
                dirSizes[parent] = dirSizes.GetValueOrDefault(parent) + size;
                parent = Path.GetDirectoryName(parent);
            }
        }

        string rootFull = Path.GetFullPath(root).TrimEnd('\\', '/');
        int rootDepth = Segments(rootFull).Length;
        var folders = dirSizes
            // Fora a raiz e o primeiro nível (C:\Users, C:\Windows):
            // maiores itens têm que ser pastas de verdade, não o disco
            // fatiado em meia dúzia de troncos.
            .Where(kv => Segments(kv.Key).Length >= rootDepth + 2 && !IsTrunk(kv.Key))
            .Select(kv => new Item(kv.Key, kv.Value, true))
            .OrderByDescending(i => i.Size)
            .ToList();

        // Maiores pastas distintas: sem ancestral/descendente de outra já
        // escolhida, pra lista não repetir a mesma árvore.
        var picked = new List<Item>();
        foreach (var folder in folders)
        {
            if (picked.Count >= 8) break;
            bool related = picked.Any(p =>
                IsUnder(folder.Path, p.Path) || IsUnder(p.Path, folder.Path));
            if (!related) picked.Add(folder);
        }

        largestFiles.Sort((a, b) => b.Size.CompareTo(a.Size));
        return new ScanResult(byCategory, picked,
            largestFiles.Take(8).ToList(), scanned, files, inaccessible);
    }

    /// <summary>Troncos que dominariam a lista sem dizer nada útil:
    /// perfil do usuário, System32/WinSxS e afins.</summary>
    private static bool IsTrunk(string path)
    {
        string[] seg = Segments(path);
        if (seg.Length >= 2 && seg[^2].Equals("Users", StringComparison.OrdinalIgnoreCase))
            return true;
        if (seg.Length == 3 && seg[1].Equals("Windows", StringComparison.OrdinalIgnoreCase) &&
            seg[2] is "System32" or "SysWOW64" or "WinSxS" or "servicing")
            return true;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !string.IsNullOrEmpty(profile) &&
               Path.GetFullPath(path).TrimEnd('\\', '/')
                   .Equals(Path.GetFullPath(profile).TrimEnd('\\', '/'),
                           StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnder(string path, string parent)
    {
        string p = Path.GetFullPath(parent).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- Duplicados ----------------

    public sealed record DuplicateFile(string Path, long Size, DateTime ModifiedAt);
    public sealed record DuplicateGroup(string Hash, long Size, List<DuplicateFile> Files)
    {
        public long WastedBytes => Size * (Files.Count - 1);
    }

    public sealed record DuplicateResult(
        List<DuplicateGroup> Groups, long FilesChecked, int InaccessibleSkipped);

    public const long DuplicateMinBytes = 1024 * 1024; // 1 MB

    /// <summary>Pastas do usuário onde duplicados são procurados.</summary>
    public static List<string> DefaultDuplicateRoots()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>();
        foreach (var special in new[]
                 {
                     Environment.SpecialFolder.MyDocuments,
                     Environment.SpecialFolder.MyVideos,
                     Environment.SpecialFolder.MyPictures,
                     Environment.SpecialFolder.DesktopDirectory,
                 })
        {
            string p = Environment.GetFolderPath(special);
            if (!string.IsNullOrEmpty(p)) roots.Add(p);
        }
        if (!string.IsNullOrEmpty(profile))
            roots.Add(Path.Combine(profile, "Downloads"));
        return roots.Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(Directory.Exists).ToList();
    }

    /// <summary>
    /// Agrupa por tamanho igual, confirma com pré-hash (começo+fim) e
    /// fecha com SHA-256 completo. Só arquivos ≥ <paramref name="minBytes"/>.
    /// </summary>
    public static DuplicateResult FindDuplicates(
        IReadOnlyList<string> roots, long minBytes,
        IProgress<Progress>? progress, CancellationToken ct)
    {
        var bySize = new Dictionary<long, List<DuplicateFile>>();
        long checkedFiles = 0;
        int inaccessible = 0;

        foreach (var root in roots)
        {
            var stack = new Stack<string>();
            try
            {
                var info = new DirectoryInfo(root);
                if (!info.Exists ||
                    (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                stack.Push(info.FullName);
            }
            catch { inaccessible++; continue; }

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string dir = stack.Pop();
                IEnumerable<FileSystemInfo> entries;
                try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
                catch { inaccessible++; continue; }
                try
                {
                    foreach (var entry in entries)
                    {
                        try
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;
                            if (entry is DirectoryInfo sub) stack.Push(sub.FullName);
                            else if (entry is FileInfo file && file.Length >= minBytes)
                            {
                                checkedFiles++;
                                if (!bySize.TryGetValue(file.Length, out var list))
                                    bySize[file.Length] = list = new List<DuplicateFile>();
                                list.Add(new DuplicateFile(
                                    file.FullName, file.Length, file.LastWriteTime));
                            }
                        }
                        catch { inaccessible++; }
                    }
                }
                catch { inaccessible++; }
                progress?.Report(new Progress(checkedFiles, 0, dir));
            }
        }

        var groups = new List<DuplicateGroup>();
        foreach (var (size, sameSize) in bySize.Where(kv => kv.Value.Count > 1))
        {
            ct.ThrowIfCancellationRequested();
            // Pré-hash: primeiros e últimos 64 KB.
            var byPreHash = new Dictionary<string, List<DuplicateFile>>();
            foreach (var file in sameSize)
            {
                string? pre = TryHash(file.Path, partial: true);
                if (pre == null) { inaccessible++; continue; }
                if (!byPreHash.TryGetValue(pre, out var list))
                    byPreHash[pre] = list = new List<DuplicateFile>();
                list.Add(file);
            }
            foreach (var candidates in byPreHash.Values.Where(l => l.Count > 1))
            {
                var byFull = new Dictionary<string, List<DuplicateFile>>();
                foreach (var file in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    string? full = TryHash(file.Path, partial: false);
                    if (full == null) { inaccessible++; continue; }
                    if (!byFull.TryGetValue(full, out var list))
                        byFull[full] = list = new List<DuplicateFile>();
                    list.Add(file);
                    progress?.Report(new Progress(checkedFiles, size, file.Path));
                }
                foreach (var (hash, files) in byFull.Where(kv => kv.Value.Count > 1))
                {
                    // A cópia mais antiga é a "manter" sugerida.
                    files.Sort((a, b) => a.ModifiedAt.CompareTo(b.ModifiedAt));
                    groups.Add(new DuplicateGroup(hash, size, files));
                }
            }
        }

        groups.Sort((a, b) => b.WastedBytes.CompareTo(a.WastedBytes));
        return new DuplicateResult(groups, checkedFiles, inaccessible);
    }

    private static string? TryHash(string path, bool partial)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var sha = SHA256.Create();
            if (!partial)
                return Convert.ToHexString(sha.ComputeHash(stream));
            const int chunk = 64 * 1024;
            var buffer = new byte[chunk];
            int read = stream.Read(buffer, 0, chunk);
            sha.TransformBlock(buffer, 0, read, null, 0);
            if (stream.Length > chunk)
            {
                stream.Seek(-chunk, SeekOrigin.End);
                read = stream.Read(buffer, 0, chunk);
                sha.TransformBlock(buffer, 0, read, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash!);
        }
        catch { return null; }
    }

    /// <summary>
    /// Move os duplicados selecionados pra quarentena existente.
    /// Cada caminho é revalidado dentro das pastas do usuário e
    /// reparse points são recusados. Nunca apaga de vez.
    /// </summary>
    public static CleanupEngine.CleanResult QuarantineDuplicates(
        CleanupEngine engine, IReadOnlyList<string> roots,
        IReadOnlyList<DuplicateFile> selected, CancellationToken ct)
    {
        var manifest = engine.BeginOperation("Arquivos duplicados");
        int seq = 0;
        foreach (var file in selected)
        {
            seq++;
            manifest.Items.Add(new CleanupEngine.ManifestItem
            {
                Original = file.Path,
                Stored = Path.Combine("files",
                    seq.ToString("D6") + Path.GetExtension(file.Path)),
                Size = file.Size,
                ModifiedAt = file.ModifiedAt,
                Status = CleanupEngine.ItemStatus.Planned,
                Kind = "Duplicado",
            });
        }
        engine.SaveManifest(manifest);
        Directory.CreateDirectory(
            Path.Combine(engine.OperationPath(manifest.Id), "files"));

        int done = 0, skipped = 0;
        long freed = 0, skippedBytes = 0;
        for (int i = 0; i < selected.Count; i++)
        {
            if (ct.IsCancellationRequested) break;
            var file = selected[i];
            var item = manifest.Items[i];
            try
            {
                if (!roots.Any(r => IsUnder(file.Path, r)))
                    throw new InvalidOperationException("fora das pastas do usuário");
                var info = new FileInfo(file.Path);
                if (!info.Exists) throw new FileNotFoundException(file.Path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("reparse point");
                string dest = Path.Combine(
                    engine.OperationPath(manifest.Id), item.Stored);
                File.Move(file.Path, dest);
                item.Status = CleanupEngine.ItemStatus.Moved;
                done++;
                freed += file.Size;
            }
            catch
            {
                item.Status = CleanupEngine.ItemStatus.Skipped;
                skipped++;
                skippedBytes += file.Size;
            }
        }
        engine.SaveManifest(manifest);
        return new CleanupEngine.CleanResult(
            manifest.Id, done, freed, skipped, skippedBytes, true);
    }

    /// <summary>
    /// Apaga os duplicados selecionados DE VEZ (v1.2.3, pedido do
    /// Fábio): sem quarentena, sem Desfazer. Mesmas revalidações da
    /// quarentena — cada caminho dentro das pastas do usuário,
    /// reparse point recusado — e falha item a item sem parar os
    /// demais. A cópia "manter" nunca entra na seleção (travada na
    /// tela) e aqui só sai o que foi passado explicitamente.
    /// </summary>
    public static CleanupEngine.CleanResult DeleteDuplicates(
        IReadOnlyList<string> roots,
        IReadOnlyList<DuplicateFile> selected, CancellationToken ct)
    {
        int done = 0, skipped = 0;
        long freed = 0, skippedBytes = 0;
        foreach (var file in selected)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                if (!roots.Any(r => IsUnder(file.Path, r)))
                    throw new InvalidOperationException("fora das pastas do usuário");
                var info = new FileInfo(file.Path);
                if (!info.Exists) throw new FileNotFoundException(file.Path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("reparse point");
                long size = info.Length;
                if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                    info.Attributes &= ~FileAttributes.ReadOnly;
                File.Delete(file.Path);
                done++;
                freed += size;
            }
            catch
            {
                skipped++;
                skippedBytes += file.Size;
            }
        }
        return new CleanupEngine.CleanResult(
            "", done, freed, skipped, skippedBytes, false);
    }
}
