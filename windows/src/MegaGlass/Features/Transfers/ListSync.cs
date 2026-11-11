// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.Diagnostics;

namespace MegaGlass.Features.Transfers;

internal static class ListSync
{
    /// Makes `target` hold `desired`, in its order, with the fewest changes: a list keeps its
    /// rows, its scroll position and its focus when a few items come or go.
    public static void Apply<T>(ObservableCollection<T> target, IReadOnlyList<T> desired) where T : class
    {
        var wanted = new HashSet<T>(desired, ReferenceEqualityComparer.Instance);
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i])) target.RemoveAt(i);
        }
        var present = new HashSet<T>(target, ReferenceEqualityComparer.Instance);
        var place = new Dictionary<T, int>(desired.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < desired.Count; i++) place[desired[i]] = i;
        for (int i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            while (i >= target.Count || !ReferenceEquals(target[i], item))
            {
                if (!present.Contains(item))
                {
                    target.Insert(i, item);
                    present.Add(item);
                    break;
                }
                // `item` is further down. When the item here belongs further away than that, it
                // goes out and comes back at its place: one item that goes down the list (a
                // transfer that finished) is two changes, not a move of each item below it.
                int from = i + 1;
                while (!ReferenceEquals(target[from], item)) from++;
                var here = target[i];
                if (place[here] - i > from - i)
                {
                    target.RemoveAt(i);
                    present.Remove(here);
                    continue;
                }
                target.RemoveAt(from);
                target.Insert(i, item);
                break;
            }
        }
        Debug.Assert(target.Count == desired.Count);
    }
}

/// File Explorer actions for local paths.
internal static class ShellFolders
{
    /// Opens the folder of a file or folder in File Explorer, with the item selected. Throws
    /// when neither the item nor its folder exists.
    public static async Task ShowInFolder(string path)
    {
        await Task.Run(() =>
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                // Paths cannot contain quotes, so the quoted path is one argument.
                Start("explorer.exe", $"/select,\"{path}\"");
                return;
            }
            string? parent = Path.GetDirectoryName(path);
            if (parent is not null && Directory.Exists(parent))
            {
                Start("explorer.exe", $"\"{parent}\"");
                return;
            }
            throw new DirectoryNotFoundException($"“{path}” is no longer on this PC.");
        });
    }

    public static async Task OpenFolder(string path)
    {
        await Task.Run(() =>
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"The folder “{path}” is not available. Check that its drive is connected.");
            Start("explorer.exe", $"\"{path}\"");
        });
    }

    private static void Start(string file, string arguments)
    {
        // The full path: CreateProcess would look in the app folder and the current folder first.
        string program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), file);
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false });
    }
}
