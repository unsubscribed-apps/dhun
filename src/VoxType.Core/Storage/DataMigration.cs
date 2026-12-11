using VoxType.Core.Diagnostics;

namespace VoxType.Core.Storage;

/// <summary>
/// Carries the user's data over from the product's former name (<see cref="Product.FormerName"/>) on the first start
/// under the new one: settings and usage from the roaming folder; logs, metrics, history, Voice check recordings and the
/// Private models from the local one (one folder on a Mac). Everything is moved, not copied: a rename on the same disk, so
/// the models' 700 MB cost nothing. Nothing already in the new folder is replaced, so a second start finds nothing to do.
/// </summary>
public static class DataMigration
{
    /// <summary>Moves the former name's folders into this name's. Only for the normal profile; returns what moved.</summary>
    public static IReadOnlyList<string> FromFormerName()
    {
        if (Product.Profile is not null) return [];
        var moved = new List<string>();
        foreach (var root in new[] { Product.RoamingRoot, Product.LocalRoot }.Distinct(StringComparer.OrdinalIgnoreCase))
            moved.AddRange(Merge(Path.Combine(root, Product.FormerName), Path.Combine(root, Product.DataFolder)));
        return moved;
    }

    /// <summary>
    /// Moves what is in <paramref name="from"/> into <paramref name="to"/>, folder by folder, never over anything already
    /// there, then removes <paramref name="from"/> if nothing is left in it. An item that can't move (in use, no rights) stays
    /// where it was. Returns the paths that moved.
    /// </summary>
    public static IReadOnlyList<string> Merge(string from, string to)
    {
        var moved = new List<string>();
        if (!Directory.Exists(from)) return moved;
        if (!Directory.Exists(to) && !File.Exists(to))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(to))!);
            if (TryMove(() => Directory.Move(from, to), from))
            {
                moved.Add(from);
                return moved;
            }
        }
        Directory.CreateDirectory(to);
        foreach (var entry in Directory.EnumerateFileSystemEntries(from).ToList())
        {
            var target = Path.Combine(to, Path.GetFileName(entry));
            if (Directory.Exists(entry))
            {
                if (!File.Exists(target)) moved.AddRange(Merge(entry, target));
            }
            else if (!File.Exists(target) && !Directory.Exists(target) && TryMove(() => File.Move(entry, target), entry))
            {
                moved.Add(entry);
            }
        }
        try
        {
            if (!Directory.EnumerateFileSystemEntries(from).Any()) Directory.Delete(from);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind is harmless.
        }
        return moved;
    }

    private static bool TryMove(Action move, string what)
    {
        try
        {
            move();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"Couldn't move {what} over from {Product.FormerName}", ex);
            return false;
        }
    }
}
