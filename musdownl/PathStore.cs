using System;
using System.IO;

namespace musdownl
{
    /// <summary>
    /// Превращает пути в переносимые. Всё, что записывается или показывается
    /// (лог, статусы, сохранённые объекты), хранится относительно корня программы,
    /// а абсолютный путь получается только в момент обращения к файловой системе.
    /// Так папку с программой можно переносить целиком, и старые записи останутся верными.
    /// </summary>
    internal static class StorePath
    {
        /// <summary>Разделитель в сохраняемом виде — всегда прямой слэш.</summary>
        private static char StoredSeparator
        {
            get { return '/'; }
        }

        /// <summary>Превращает абсолютный путь в сохраняемый: относительный от корня, если можно.</summary>
        public static string ToStored(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path;

            try
            {
                string full = Path.GetFullPath(path);
                string root = AppPaths.Root;

                if (string.IsNullOrWhiteSpace(root))
                    return full;

                string rootFull = Path.GetFullPath(root)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                    return full; // Вне корня программы — оставляем как есть.

                return full.Substring(rootFull.Length).Replace(Path.DirectorySeparatorChar, StoredSeparator);
            }
            catch
            {
                return path;
            }
        }

        /// <summary>Превращает сохраняемый путь обратно в абсолютный.</summary>
        public static string ToAbsolute(string stored)
        {
            if (string.IsNullOrWhiteSpace(stored))
                return stored;

            try
            {
                if (Path.IsPathRooted(stored))
                    return Path.GetFullPath(stored);

                string root = AppPaths.Root;
                if (string.IsNullOrWhiteSpace(root))
                    root = AppDomain.CurrentDomain.BaseDirectory;

                string relative = stored.Replace(StoredSeparator, Path.DirectorySeparatorChar);
                return Path.GetFullPath(Path.Combine(root, relative));
            }
            catch
            {
                return stored;
            }
        }
    }
}
