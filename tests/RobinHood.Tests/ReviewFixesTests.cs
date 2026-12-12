using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using RobinHood.Models;
using RobinHood.Services;
using Xunit;

namespace RobinHood.Tests;

/// <summary>Regression tests for defects found and fixed in the 0.9.2 code review.</summary>
public class ReviewFixesTests : IDisposable
{
    private readonly string _root;

    public ReviewFixesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "RobinHood_Review_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            // Remove junctions first (deleting a junction never touches its target).
            foreach (var d in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories)
                         .Where(d => new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)).ToList())
                Directory.Delete(d);
            Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    private static byte[] FakePe(bool x64)
    {
        var b = new byte[4096];
        b[0] = (byte)'M'; b[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(b, 0x3C);
        b[0x80] = (byte)'P'; b[0x81] = (byte)'E';
        BitConverter.GetBytes((ushort)(x64 ? 0x8664 : 0x014c)).CopyTo(b, 0x84);
        return b;
    }

    private static bool CreateJunction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        p.WaitForExit(10_000);
        return Directory.Exists(link);
    }

    [Theory]
    [InlineData("../../Windows", "Windows")]
    [InlineData("./saves/../x", "saves/x")]
    [InlineData("C:/evil", "evil")]
    [InlineData("..", "GSE_Saves")]
    [InlineData("my saves", "my saves")]
    public void LegacyLocalSave_NeverLeavesTheGameFolder(string input, string expected)
    {
        var profile = new GbeConfigProfile { UsePortableSaves = true, LocalSavePath = input };
        Assert.Equal(expected, LegacyConfigAdapter.BuildLocalSaveFile(profile));
    }

    [Fact]
    public void CorruptRollbackManifest_IsKeptOnce_NotOnEveryRead()
    {
        var journal = new RollbackJournalService();
        File.WriteAllText(journal.GetManifestPath(_root), "{ this is not json");

        for (int i = 0; i < 5; i++) journal.LoadOrCreateManifest(_root);

        Assert.Single(Directory.GetFiles(_root, RollbackJournalService.ManifestFileName + ".corrupt-*.json"));
    }

    [Fact]
    public void UnreadablePreferences_AreCopiedAside_BeforeDefaultsReplaceThem()
    {
        string data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "preferences.json"), "{ broken");

        var storage = new StorageService(data);
        storage.LoadPreferences();

        Assert.NotNull(storage.LastPreferencesBackupPath);
        Assert.Equal("{ broken", File.ReadAllText(storage.LastPreferencesBackupPath!));
    }

    [Fact]
    public void Scanner_AndJournal_DoNotFollowJunctionsOutOfTheGameFolder()
    {
        string game = Path.Combine(_root, "Game");
        string outside = Path.Combine(_root, "Outside");
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(game, "steam_api64.dll"), FakePe(true));
        File.WriteAllBytes(Path.Combine(outside, "steam_api.dll"), FakePe(false));
        File.WriteAllText(Path.Combine(outside, "x.dll" + RollbackJournalService.BackupSuffix), "backup outside");
        if (!CreateJunction(Path.Combine(game, "linked"), outside)) return; // junctions unavailable here

        var scanned = new GameScannerService().ScanGameFolder(game, new GbeConfigProfile());

        Assert.Single(scanned.DetectedDlls);
        Assert.Equal("steam_api64.dll", scanned.DetectedDlls[0].FileName);
        Assert.False(new RollbackJournalService().HasManifestOrBackups(game));
        Assert.False(scanned.IsPatched);
    }
}
