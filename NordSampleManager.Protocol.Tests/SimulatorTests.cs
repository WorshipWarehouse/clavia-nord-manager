using NordSampleManager.Protocol;
using NordSampleManager.Protocol.Records;
using NordSampleManager.Protocol.Transport;

namespace NordSampleManager.Protocol.Tests;

/// <summary>
/// Integration tests for <see cref="SimulatedNordDevice"/>: run the real NordClient
/// command sequences against the offline snapshot and check the library loads.
/// </summary>
public class SimulatorTests
{
    private static async Task<NordClient> ConnectAsync(SimulatedNordDevice device)
    {
        var client = new NordClient(device);
        await client.ConnectAsync();
        return client;
    }

    [Fact]
    public async Task OfflineSnapshot_LoadsAllLibraries()
    {
        var device = new SimulatedNordDevice();
        using var client = await ConnectAsync(device);

        var categories = await client.QueryBanksAtoPAsync();
        Assert.Equal(16, categories.Count);

        var programs = await client.QueryAllProgramsAsync();
        Assert.Equal(327, programs.Count);
        var firstProgram = programs.First(p => p.BankId == 0 && p.ItemIndex == 0);
        Assert.Equal("Royal Grand 3D", firstProgram.Name);
        Assert.Equal("White Grand XL 6.3", firstProgram.PianoA);

        var pianos = await client.QueryAllPianoNamesAsync();
        Assert.Equal(39, pianos.Count);
        Assert.Equal("White Grand XL 6.3", pianos[0].Name);
        Assert.True(client.PianoStorage.FreeBytes > 0);

        var samples = await client.QueryAllSampLibAsync();
        Assert.Equal(231, samples.Count);
        Assert.True(client.SampLibStorage.FreeBytes > 0);

        var synths = await client.QueryAllSynthsAsync();
        Assert.Equal(301, synths.Count);
        Assert.Equal(400, client.SynthStorage.TotalBytes);

        var songs = await client.QueryAllSongsAsync();
        Assert.Equal(14, songs.Count);
        Assert.Equal("Grand Pianos", songs[0].Name);
        Assert.Equal(5, songs[0].Programs.Count);
        Assert.Equal("Royal Grand 3D", songs[0].Programs[0]);
    }

    [Fact]
    public async Task DeleteRenameSwap_UpdateOfflineSnapshot()
    {
        var device = new SimulatedNordDevice();
        using var client = await ConnectAsync(device);

        await client.RenameProgramAsync(0, 0, "Renamed Grand", (uint)ProgramCategory.Grand);
        await client.DeleteProgramAsync(13, 0);
        await client.SwapProgramsAsync(0, 1, 0, 2);

        var programs = await client.QueryAllProgramsAsync();
        Assert.Equal(326, programs.Count);
        Assert.Equal("Renamed Grand", programs.Single(p => p.BankId == 0 && p.ItemIndex == 0).Name);
        Assert.Equal("B3 Jazzy Joey", programs.Single(p => p.BankId == 0 && p.ItemIndex == 1).Name);
        Assert.Equal("Hybrid Super MW", programs.Single(p => p.BankId == 0 && p.ItemIndex == 2).Name);
        Assert.DoesNotContain(programs, p => p.BankId == 13 && p.ItemIndex == 0);
    }

    [Fact]
    public async Task InstallPianoAndSample_UpdateOfflineSnapshot()
    {
        var device = new SimulatedNordDevice();
        using var client = await ConnectAsync(device);

        // Piano install with delete runs the flash-compaction polling loop.
        await client.InstallPianoAsync(0, 0, "NewPiano", new byte[300], deleteExisting: true);
        var pianos = await client.QueryAllPianoNamesAsync();
        var piano = pianos.Single(p => p.CategoryIndex == 0 && p.Location == 0);
        Assert.Equal("NewPiano", piano.Name);

        await client.InstallSampleAsync(300, "NewSample", new byte[100], 0x00010000, deleteExisting: false);
        var samples = await client.QueryAllSampLibAsync();
        Assert.Equal("NewSample", samples.Single(s => s.Location == 300).Name);
    }
}
