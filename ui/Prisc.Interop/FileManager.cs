using System;

namespace Prisc.Interop
{
    /// <summary>The OS file manager: Explorer, Finder, or the Linux desktop's own.</summary>
    public static unsafe class FileManager
    {
        /// <summary>
        /// Shows <paramref name="path"/> (absolute; a file or a directory) selected in its folder
        /// (<c>prisc_file_manager_reveal</c>). On Windows an Explorer window already open on the folder
        /// comes to the front with its selection moved, rather than another one opening. Returns false,
        /// having opened nothing, when there is nothing at the path. Throws
        /// <see cref="InteropException"/> for an empty or relative path or a NUL
        /// (<see cref="InteropStatus.InvalidArg"/>) and when the file manager could not be asked
        /// (<see cref="InteropStatus.Os"/>). Any thread, but it can take seconds, so not one the UI
        /// waits on.
        /// </summary>
        public static bool Reveal(string path)
        {
            ArgumentNullException.ThrowIfNull(path);
            InteropLibrary.Require();
            byte[] utf8 = Utf8.Bytes(path);
            fixed (byte* p = utf8)
            {
                return Native.Check(NativeMethods.prisc_file_manager_reveal(p, (nuint)utf8.Length),
                    "prisc_file_manager_reveal") == InteropStatus.Ok;
            }
        }
    }
}
