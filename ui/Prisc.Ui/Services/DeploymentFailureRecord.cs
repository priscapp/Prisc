using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Prisc.UI
{
    /// <summary>
    /// What <see cref="SparsePackageManager"/> remembers across starts about the deployment
    /// service refusing one app version: that its registration failed (and with what message, for
    /// the settings page), and which failures have already been reported to Sentry. It lives in a
    /// small text file in the install root, so every process of the install shares it, the
    /// Velopack hooks included (they run before settings are loaded and must not write them), and
    /// an uninstall removes it. A record written by another app version reads as empty, so an
    /// update tries the registration again and reports a failure afresh.
    /// </summary>
    /// <remarks>Format, one entry per line: <c>version=&lt;app version&gt;</c> first, then at most
    /// one <c>failed=&lt;message&gt;</c> and any number of <c>reported=&lt;operation&gt; 0x&lt;HRESULT&gt;</c>.
    /// Unknown lines are ignored.</remarks>
    public sealed class DeploymentFailureRecord
    {
        private const string VersionPrefix = "version=";
        private const string FailedPrefix = "failed=";
        private const string ReportedPrefix = "reported=";

        private readonly SortedSet<string> _reported = new(StringComparer.Ordinal);

        private DeploymentFailureRecord(string version) => Version = version ?? "";

        /// <summary>The app version this record belongs to.</summary>
        public string Version { get; }

        /// <summary>The error of this version's failed registration, or null when it has not
        /// failed (or succeeded since).</summary>
        public string FailedRegistration { get; private set; }

        /// <summary>Whether there is nothing to remember (the file can go).</summary>
        public bool IsEmpty => FailedRegistration == null && _reported.Count == 0;

        /// <summary>The identity of one reported failure: the operation and the HRESULT, so a
        /// different failure of the same version is still reported once.</summary>
        public static string ReportKey(string operation, long nativeCode)
            => operation + " 0x" + unchecked((uint)nativeCode).ToString("X8", CultureInfo.InvariantCulture);

        /// <summary>The record in <paramref name="text"/> when it belongs to
        /// <paramref name="currentVersion"/>; otherwise (no file, another version, unreadable) an
        /// empty one for that version.</summary>
        public static DeploymentFailureRecord Parse(string text, string currentVersion)
        {
            var record = new DeploymentFailureRecord(currentVersion);
            if (String.IsNullOrEmpty(text))
                return record;

            var lines = text.Split('\n');
            if (!String.Equals(lines[0].TrimEnd('\r'), VersionPrefix + record.Version, StringComparison.Ordinal))
                return record;

            foreach (var raw in lines)
            {
                var line = raw.TrimEnd('\r');
                if (line.StartsWith(FailedPrefix, StringComparison.Ordinal))
                    record.FailedRegistration = line.Substring(FailedPrefix.Length);
                else if (line.StartsWith(ReportedPrefix, StringComparison.Ordinal) && line.Length > ReportedPrefix.Length)
                    record._reported.Add(line.Substring(ReportedPrefix.Length));
            }

            return record;
        }

        /// <summary>Records that this version's registration failed with <paramref name="message"/>
        /// (one line: line breaks become spaces).</summary>
        public void SetFailedRegistration(string message)
        {
            var oneLine = (message ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
            FailedRegistration = oneLine.Length > 0 ? oneLine : "The deployment service refused the registration.";
        }

        /// <summary>Forgets the failed registration (it has since succeeded).</summary>
        public void ClearFailedRegistration() => FailedRegistration = null;

        /// <summary>Marks <paramref name="key"/> (<see cref="ReportKey"/>) as reported. Returns
        /// true the first time for this version, false when it already was.</summary>
        public bool MarkReported(string key) => _reported.Add(key);

        /// <summary>The file's text.</summary>
        public string Serialize()
        {
            var text = new StringBuilder();
            text.Append(VersionPrefix).Append(Version).Append('\n');
            if (FailedRegistration != null)
                text.Append(FailedPrefix).Append(FailedRegistration).Append('\n');
            foreach (var key in _reported)
                text.Append(ReportedPrefix).Append(key).Append('\n');
            return text.ToString();
        }
    }
}
