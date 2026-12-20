namespace iDownloader;

/// <summary>Jeden plik do wysłania. RelPath to ścieżka na iPhonie wewnątrz folderu z datą (separator "/").</summary>
public record FileItem(string FullPath, string RelPath, long Size);

public record ScanResult(List<FileItem> Files, List<string> Skipped, int Folders)
{
    public long TotalBytes => Files.Sum(f => f.Size);
}

/// <summary>Rekurencyjnie zbiera pliki z wybranych folderów i plików.</summary>
public static class Scanner
{
    public static ScanResult Scan(IEnumerable<string> inputs, CancellationToken ct)
    {
        var files = new List<FileItem>();
        var skipped = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int folders = 0;

        void Add(string full, string rel)
        {
            if (!seen.Add(full)) return; // ten sam plik wybrany dwa razy (np. folder i jego podfolder)
            try
            {
                using var h = File.OpenHandle(full, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                files.Add(new FileItem(full, rel, RandomAccess.GetLength(h)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(full);
            }
        }

        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();

            if (Directory.Exists(input))
            {
                folders++;
                string full = Path.GetFullPath(input);
                string root = UniqueRoot(RootName(full), rootNames);
                foreach (var f in EnumerateFiles(full, ct))
                    Add(f, root + "/" + Path.GetRelativePath(full, f).Replace('\\', '/'));
            }
            else if (File.Exists(input))
            {
                string full = Path.GetFullPath(input);
                Add(full, UniqueRoot(Path.GetFileName(full), rootNames));
            }
        }

        files.Sort((a, b) => string.Compare(a.RelPath, b.RelPath, StringComparison.OrdinalIgnoreCase));
        return new ScanResult(files, skipped, folders);
    }

    static string RootName(string fullDir)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullDir));
        return name.Length > 0 ? name : "Dysk_" + char.ToUpperInvariant(fullDir[0]);
    }

    static string UniqueRoot(string name, HashSet<string> used)
    {
        string candidate = name;
        for (int i = 2; !used.Add(candidate); i++)
        {
            string ext = Path.GetExtension(name);
            string stem = ext.Length > 0 ? name[..^ext.Length] : name;
            candidate = $"{stem} ({i}){ext}";
        }
        return candidate;
    }

    /// <summary>
    /// Własna rekurencja zamiast Directory.EnumerateFiles: pomija dowiązania i junctiony (zapętlenia),
    /// ale nie pomija plików „w chmurze” OneDrive, które też są punktami ponownej analizy.
    /// </summary>
    static IEnumerable<string> EnumerateFiles(string root, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(stack.Pop()).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var e in entries)
            {
                if ((e.Attributes & FileAttributes.System) != 0) continue; // desktop.ini, $RECYCLE.BIN…
                if (e is DirectoryInfo d)
                {
                    if (d.LinkTarget == null) stack.Push(d.FullName);
                }
                else
                {
                    yield return e.FullName;
                }
            }
        }
    }
}
