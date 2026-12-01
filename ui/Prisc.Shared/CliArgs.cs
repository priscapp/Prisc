using System;

namespace Prisc
{
    /// <summary>What a command line asks the app to do.</summary>
    public enum CliCommandKind
    {
        /// <summary>Nothing: an empty command line (or a command word with no paths).</summary>
        None,

        /// <summary>Upload the paths (<c>upload "path" ...</c>, or legacy bare paths).</summary>
        Upload,

        /// <summary>Open the paths in the image editor (<c>edit "path" ...</c>).</summary>
        Edit,
    }

    /// <summary>A parsed command line: the command and the paths it applies to (never null).</summary>
    public readonly record struct CliCommand(CliCommandKind Kind, string[] Paths)
    {
        public static CliCommand None { get; } = new(CliCommandKind.None, Array.Empty<string>());

        /// <summary>Whether there is anything to do: a command with at least one path.</summary>
        public bool HasWork => Kind != CliCommandKind.None && Paths is { Length: > 0 };
    }

    /// <summary>
    /// The app's command-line surface. Explorer integrations (the Win11 shell extension, the
    /// "Open with" registration, the classic registry verb earlier builds registered) launch
    /// <c>Prisc.Ui.exe upload "path" ...</c> or <c>Prisc.Ui.exe edit "path" ...</c>; bare paths —
    /// files dragged onto the exe, shortcuts from before the commands existed — remain accepted
    /// as an implicit upload. The launch-origin flags (<c>--autostarted</c>, <c>--updated</c>) never
    /// reach here — Program strips them before anything else sees the command line.
    /// </summary>
    public static class CliArgs
    {
        public const string UploadCommand = "upload";
        public const string EditCommand = "edit";

        /// <summary>The command an argument list carries: a leading "upload" or "edit" command
        /// word and the paths after it, or an implicit upload of the whole list when it is legacy
        /// bare paths. A command word with no paths is <see cref="CliCommandKind.None"/>.</summary>
        public static CliCommand Parse(string[] args)
        {
            if (args == null || args.Length == 0)
                return CliCommand.None;

            // a real path is always absolute here (Explorer hands verbs fully-qualified
            // paths), so a bare "upload" / "edit" token can only be the command word
            CliCommandKind kind;
            string[] paths;
            if (String.Equals(args[0], UploadCommand, StringComparison.OrdinalIgnoreCase))
                (kind, paths) = (CliCommandKind.Upload, args[1..]);
            else if (String.Equals(args[0], EditCommand, StringComparison.OrdinalIgnoreCase))
                (kind, paths) = (CliCommandKind.Edit, args[1..]);
            else
                (kind, paths) = (CliCommandKind.Upload, args);

            return paths.Length == 0 ? CliCommand.None : new CliCommand(kind, paths);
        }

        /// <summary>The file paths an argument list asks to upload: the arguments after a
        /// leading "upload" command, or the whole list when it is legacy bare paths. Never
        /// null; an empty result means the arguments carried nothing to upload (an
        /// <c>edit</c> command included).</summary>
        public static string[] ExtractUploadPaths(string[] args)
        {
            var command = Parse(args);
            return command.Kind == CliCommandKind.Upload ? command.Paths : Array.Empty<string>();
        }

        /// <summary>The file paths an argument list asks to open in the editor: the arguments
        /// after a leading "edit" command. Never null.</summary>
        public static string[] ExtractEditPaths(string[] args)
        {
            var command = Parse(args);
            return command.Kind == CliCommandKind.Edit ? command.Paths : Array.Empty<string>();
        }


        /// <summary>The executable of a classic Explorer verb command line in the shape earlier
        /// builds registered, <c>"&lt;exe&gt;" upload "%1"</c> (or with the path unquoted), or null when
        /// <paramref name="command"/> is not such an upload verb. Used to recognise those verbs
        /// before removing them.</summary>
        public static string ParseUploadVerbExecutable(string command)
        {
            if (String.IsNullOrWhiteSpace(command))
                return null;

            command = command.Trim();
            string exe, rest;
            if (command[0] == '"')
            {
                var close = command.IndexOf('"', 1);
                if (close < 0)
                    return null;

                exe = command.Substring(1, close - 1);
                rest = command.Substring(close + 1);
            }
            else
            {
                var space = command.IndexOf(' ');
                if (space < 0)
                    return null;

                exe = command.Substring(0, space);
                rest = command.Substring(space);
            }

            var expected = UploadCommand + " \"%1\"";
            if (exe.Length == 0 || !String.Equals(rest.Trim(), expected, StringComparison.OrdinalIgnoreCase))
                return null;

            return exe;
        }
    }
}
