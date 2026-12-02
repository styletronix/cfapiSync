using Microsoft.Win32;

using System;
using System.IO;

public class SyncProviderUtils
{
    internal const string RecycleDirectoryName = "$Recycle.bin";

    internal static string CreateVersionedBackupPath(string root, string relativePath)
    {
        string path = ResolveSyncPath(Path.Combine(root, RecycleDirectoryName), relativePath);
        string versionDirectory = Path.Combine(Path.GetDirectoryName(path),
            $"{DateTime.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(versionDirectory);
        return Path.Combine(versionDirectory, Path.GetFileName(path));
    }

    internal static string GetRelativePathWithinRoot(string root, string fullPath)
    {
        string prefix = root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        if (string.Equals(prefix, fullPath.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Path is outside the sync root: " + fullPath);

        return fullPath.Substring(prefix.Length);
    }

    internal static string ResolveSyncPath(string root, string relativePath, bool allowRoot = false)
    {
        if (Path.IsPathRooted(relativePath))
            throw new UnauthorizedAccessException("Expected a relative sync path: " + relativePath);

        string fullRoot = Path.GetFullPath(root);
        string fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (GetRelativePathWithinRoot(fullRoot, fullPath).Length == 0 && !allowRoot)
            throw new UnauthorizedAccessException("Operation requires a path below the sync root.");

        return fullPath;
    }

    public static void SetUserSetting(string name, string categorie, object value, RegistryValueKind valueKind)
    {
        if (string.IsNullOrEmpty(categorie))
        {
            categorie = "";
        }
        else
        {
            categorie = "\\" + categorie;
        }

        using RegistryKey myKey = Registry.CurrentUser.CreateSubKey("Software\\Styletronix.net\\CfapiSync{0}" + categorie);

        if (value == null)
        {
            myKey.DeleteValue(name);
        }
        else
        {
            myKey.SetValue(name, value, valueKind);
        }

        myKey.Close();
    }
    public static object GetUserSetting(string name, string categorie, object defaultValue)
    {
        if (string.IsNullOrEmpty(categorie))
        {
            categorie = "";
        }
        else
        {
            categorie = "\\" + categorie;
        }

        using RegistryKey myKey = Registry.CurrentUser.OpenSubKey("Software\\Styletronix.net\\CfapiSync{0}" + categorie);

        if (myKey == null)
        {
            return defaultValue;
        }

        return myKey.GetValue(name, defaultValue);
    }
}
