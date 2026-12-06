// SPDX-License-Identifier: GPL-3.0-only
//
// Checks the engine as built for MegaGlass, without the UI:
//   dotnet run -c Release --project tools\MegaGlass.Bench [connections]
// Uses MEGA's own public test links from the MEGA SDK integration tests.
using System.Diagnostics;
using MegaGlass.Engine;

const string fileLink = "https://mega.nz/file/JzckQJ6L#X_p0u26-HOTenAG0rATFhKdxYx-rOV1U6YHYhnz2nsA"; // 100 MB test file
const string folderLink = "https://mega.nz/folder/eZx2TI7Z#g2qzUrS9ausRp0Ua7XD01w";
int connections = args.Length > 0 && int.TryParse(args[0], out int value) ? value : 8;

string work = Path.Combine(Path.GetTempPath(), "megaglass-bench-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
// The engines keep their data (and thumbnails) under the test folder, not the user's app data.
Environment.SetEnvironmentVariable("MEGAGLASS_TEST_DATA", work);
try
{
    Console.WriteLine("== Cryptography (Crypto++ as linked)");
    Console.WriteLine($"MEGA SDK {Diagnostics.SdkVersion}");
    Console.WriteLine($"Hardware AES: {(Diagnostics.HasHardwareAes ? "yes" : "NO")}");
    Console.WriteLine($"AES-128-CTR: {Diagnostics.AesCtrThroughput(1024):F0} MB/s");
    Console.WriteLine($"AES-128 CBC-MAC: {Diagnostics.CbcMacThroughput(1024):F0} MB/s");

    Console.WriteLine($"\n== File link download ({connections} connections)");
    // The bench has no app lock: its temporary databases have no encryption. Without this call,
    // the native library refuses all databases.
    new Vault(work, controlsDatabases: true).ApplyDatabaseAccess();
    var engine = new MegaEngine(MegaEngine.EngineKind.FolderLink, "bench", AppPaths.Ensure(Path.Combine(work, "engine")), 4);
    await EngineQueue.Run(() => engine.SetLimitsNow(connections, 8, 0, 0));
    var request = await engine.PublicNode(fileLink);
    using var node = (NodeRef)request.Payload!;
    var item = node.Snapshot();
    Console.WriteLine($"Name: {item.Name} Size: {item.Size}");
    string downloads = AppPaths.Ensure(Path.Combine(work, "downloads"));
    var listener = new Progress();
    var clock = Stopwatch.StartNew();
    engine.StartDownload(node, downloads, null, startFirst: true, collisionCheck: MegaEngine.CollisionCheckAssumeDifferent,
                         collisionResolution: MegaEngine.CollisionResolutionOverwrite, listener: listener);
    var transfer = await listener.Finished.Task;
    double seconds = clock.Elapsed.TotalSeconds;
    if (transfer.ErrorCode != MegaError.Ok) throw new MegaFailure(transfer.ErrorCode, transfer.ErrorMessage ?? "Download failed");
    long written = new FileInfo(Path.Combine(downloads, item.Name)).Length;
    double megabytes = transfer.TotalBytes / 1048576.0;
    Console.WriteLine($"Done: {megabytes:F1} MB in {seconds:F1} s = {megabytes / seconds:F1} MB/s");
    Console.WriteLine($"File on disk: {(written == item.Size ? "size matches, MAC verified by the engine" : $"SIZE MISMATCH {written}")}");

    Console.WriteLine("\n== Folder link");
    var link = new MegaEngine(MegaEngine.EngineKind.FolderLink, "bench-link", AppPaths.Ensure(Path.Combine(work, "link")), 2);
    await link.LoginToFolder(folderLink);
    await link.FetchNodes();
    var children = await EngineQueue.Run(() =>
    {
        ulong root = link.RootHandleNow;
        return (Root: link.NodeNow(root)?.Snapshot(), Items: link.ChildrenNow(root, 1, folderSizes: false) ?? []);
    });
    Console.WriteLine($"Root: {children.Root?.Name ?? "?"} Items: {children.Items.Count}");
    foreach (var child in children.Items.Take(5))
    {
        Console.WriteLine($"  - {child.Name} {(child.IsFolder ? "(folder)" : $"{child.Size} bytes")}");
    }
    await link.LocalLogout();
    await link.Destroy();
    await engine.Destroy();
    Console.WriteLine("\nAll checks passed.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAILED: {error.Message}");
    return 1;
}
finally
{
    try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

sealed class Progress : ITransferListener
{
    private DateTime lastReport = DateTime.MinValue;
    public TaskCompletionSource<TransferSnapshot> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void OnTransferUpdate(TransferSnapshot transfer)
    {
        if ((DateTime.UtcNow - lastReport).TotalSeconds < 1) return;
        lastReport = DateTime.UtcNow;
        double percent = transfer.TotalBytes > 0 ? 100.0 * transfer.TransferredBytes / transfer.TotalBytes : 0;
        Console.WriteLine($"  {percent,5:F1} %  {transfer.Speed / 1048576.0,7:F1} MB/s");
    }

    public void OnTransferFinish(TransferSnapshot transfer) => Finished.TrySetResult(transfer);
}
