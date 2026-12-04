using Prisc.UI;
using Xunit;

namespace Prisc.Ui.Tests
{
    /// <summary>The once-per-app-version memory behind <see cref="SparsePackageManager"/>'s
    /// startup sync: a failed registration stops automatic retries and a reported failure is not
    /// reported again, both only until the app version changes.</summary>
    public class DeploymentFailureRecordTests
    {
        [Fact]
        public void No_file_reads_as_an_empty_record_for_the_current_version()
        {
            var record = DeploymentFailureRecord.Parse(null, "5.2.3");
            Assert.True(record.IsEmpty);
            Assert.Null(record.FailedRegistration);
            Assert.Equal("5.2.3", record.Version);
        }

        [Fact]
        public void A_record_round_trips_for_its_own_version()
        {
            var record = DeploymentFailureRecord.Parse("", "5.2.3");
            record.SetFailedRegistration("prisc_package_add_windows failed: Os.\r\nRegistering PriscShellExt.msix failed (0x80070005)");
            Assert.True(record.MarkReported(DeploymentFailureRecord.ReportKey("shellreg.apply-sparse-package", unchecked((int)0x80070005))));

            var read = DeploymentFailureRecord.Parse(record.Serialize(), "5.2.3");
            Assert.Equal("prisc_package_add_windows failed: Os. Registering PriscShellExt.msix failed (0x80070005)", read.FailedRegistration);
            Assert.False(read.MarkReported("shellreg.apply-sparse-package 0x80070005"), "already reported for this version");
            Assert.True(read.MarkReported("shellreg.apply-sparse-package 0x80073CF9"), "a different failure is reported once too");
        }

        [Fact]
        public void Another_versions_record_reads_as_empty_so_an_update_retries_and_reports_again()
        {
            var old = DeploymentFailureRecord.Parse(null, "5.2.2");
            old.SetFailedRegistration("denied");
            old.MarkReported("shellreg.apply-sparse-package 0x80070005");

            var current = DeploymentFailureRecord.Parse(old.Serialize(), "5.2.3");
            Assert.True(current.IsEmpty);
            Assert.True(current.MarkReported("shellreg.apply-sparse-package 0x80070005"));
        }

        [Fact]
        public void Clearing_the_failure_keeps_what_was_reported()
        {
            var record = DeploymentFailureRecord.Parse(null, "5.2.3");
            record.SetFailedRegistration("denied");
            record.MarkReported("shellreg.read-sparse-package 0x80070005");
            record.ClearFailedRegistration();

            var read = DeploymentFailureRecord.Parse(record.Serialize(), "5.2.3");
            Assert.Null(read.FailedRegistration);
            Assert.False(read.IsEmpty);
            Assert.False(read.MarkReported("shellreg.read-sparse-package 0x80070005"));
        }

        [Fact]
        public void Report_keys_spell_the_hresult_as_unsigned_hex()
        {
            Assert.Equal("op 0x800705B4", DeploymentFailureRecord.ReportKey("op", unchecked((int)0x800705B4)));
            Assert.Equal("op 0x00000005", DeploymentFailureRecord.ReportKey("op", 5));
        }

        [Fact]
        public void An_empty_failure_message_still_records_the_failure()
        {
            var record = DeploymentFailureRecord.Parse(null, "5.2.3");
            record.SetFailedRegistration("  ");
            Assert.NotNull(record.FailedRegistration);
            Assert.False(record.IsEmpty);
        }
    }
}
