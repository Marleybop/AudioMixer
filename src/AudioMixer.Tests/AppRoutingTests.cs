using AudioMixer.Core.Routing;

namespace AudioMixer.Tests;

public class AppRoutingTests
{
    [Theory]
    [InlineData(@"{0.0.0.00000000}.{1be691ea-978e-46bb-aa73-4e085c9f0822}|\Device\HarddiskVolume3\Program Files (x86)\Steam\steam.exe%b{00000000-0000-0000-0000-000000000000}|1%b32708",
        @"\Device\HarddiskVolume3\Program Files (x86)\Steam\steam.exe")]
    [InlineData(@"{0.0.0.00000000}.{1be691ea}|\Device\HarddiskVolume3\a%b.exe%b{0}|1%b1", @"\Device\HarddiskVolume3\a%b.exe")] // %b can be in a path
    public void The_program_comes_out_of_a_session_id(string id, string program) =>
        Assert.Equal(program, AppRouting.ProgramFromSessionId(id));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{0.0.0.00000000}.{1be691ea}|#%b{A9EF3FD9-4240-455E-A4D5-F2B3301887B2}|1%b#")] // system sounds: no program
    [InlineData("no separators at all")]
    public void A_session_id_without_a_program_gives_none(string? id) =>
        Assert.Null(AppRouting.ProgramFromSessionId(id));
}
