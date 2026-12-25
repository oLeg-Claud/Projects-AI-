using ProvodkaNG.Core.Witsml;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class WitsmlOutboxTransferTests
{
    [Fact]
    public void SameDirectoryTransfer_CorruptQueueDoesNotDetachPrevious_ValidRetryLoadsLatest()
    {
        string root = Path.Combine(Path.GetTempPath(), "ProvodkaTransfer_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new WitsmlProjectStore();
            var workspace = store.CreateProject(root, new WellPassport { Name = "Fixture", TimeZone = "+05:00" },
                new WellborePassport { Name = "Fixture" }, createNamedSubfolder: false);
            var run = store.CreateNextRun(workspace);
            store.AddOrUpdateStation(workspace, run, new TrajectoryStationRecord
            {
                Uid = "st1", RunNumber = run.BhaRun.RunNumber, UidBhaRun = run.BhaRun.UidBhaRun,
                MdM = 100, BitMdM = 102, InclinationDeg = 3, AzimuthTrueDeg = 90, IsApproved = true
            });
            var previous = store.OpenProject(root);
            var next = store.OpenProject(root);
            int count = previous.Outbox.Count;
            Assert.True(count > 0);
            string outbox = Path.Combine(root, "outbox.json");
            var good = File.ReadAllBytes(outbox);
            File.WriteAllText(outbox, "{broken");
            Assert.ThrowsAny<Exception>(() => store.TransferWorkspaceOutbox(previous, next));
            Assert.False(previous.IsOutboxDetached);
            Assert.Equal(count, previous.Outbox.Count);
            Assert.Equal("{broken", File.ReadAllText(outbox));
            File.WriteAllBytes(outbox, good);
            store.EnqueueOutboxItem(previous, "latest", "trajectory", "WMLS_DeleteFromStore",
                "<trajectorys xmlns=\"http://www.witsml.org/schemas/1series\" version=\"1.4.1.1\"/>");
            store.SaveOutbox(previous);
            store.TransferWorkspaceOutbox(previous, next);
            Assert.True(previous.IsOutboxDetached);
            Assert.Equal(count + 1, next.Outbox.Count);
            Assert.Contains(next.Outbox, e => e.DeduplicationKey == "latest");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
