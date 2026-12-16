using AirFlash.Core;
using Xunit;
namespace AirFlash.Tests;

public sealed class SystemVolumeTests
{
    private static readonly DeviceVolumeState Ready50 = new(Actual: 50, Available: true, Status: "confirmed");

    [Theory]
    [InlineData(0f, 0)]
    [InlineData(1f, 100)]
    [InlineData(0.425f, 43)]
    [InlineData(0.004f, 0)]
    [InlineData(1.5f, 100)]
    [InlineData(-0.2f, 0)]
    [InlineData(float.NaN, 0)]
    public void ScalarMapsToWholePercent(float scalar, int expected) => Assert.Equal(expected, SystemVolume.FromScalar(scalar));

    [Fact]
    public void SingleReceiverFollowsWhenVolumeIsAvailable()
    {
        var snapshot = new SessionSnapshot(PlaybackState.Streaming, new Receiver("stereo:a", "Bedroom", ""), DeviceVolume: Ready50);
        Assert.Equal(new[] { "stereo:a" }, SystemVolume.Targets(snapshot, 30));
        Assert.Empty(SystemVolume.Targets(snapshot, 50));
        Assert.True(SystemVolume.Ready(snapshot));
    }

    [Fact]
    public void NothingFollowsBeforeVolumeIsAvailableOrOutsideStreaming()
    {
        var receiver = new Receiver("a", "Kitchen", "");
        Assert.Empty(SystemVolume.Targets(new SessionSnapshot(PlaybackState.Streaming, receiver, DeviceVolume: new()), 30));
        Assert.Empty(SystemVolume.Targets(new SessionSnapshot(PlaybackState.Connecting, receiver, DeviceVolume: Ready50), 30));
        Assert.Empty(SystemVolume.Targets(new SessionSnapshot(PlaybackState.Idle), 30));
        Assert.False(SystemVolume.Ready(new SessionSnapshot(PlaybackState.Streaming, receiver, DeviceVolume: new())));
        Assert.True(SystemVolume.Ready(new SessionSnapshot(PlaybackState.Standby, receiver, DeviceVolume: Ready50)));
    }

    [Fact]
    public void SoftwareGroupMembersAllFollowTheSameLevel()
    {
        var group = new Receiver("software:x", "Pair", "") { IsSoftwareGroup = true };
        var members = new Dictionary<string, DeviceVolumeState>
        {
            ["left"] = Ready50,
            ["right"] = new(Actual: 30, Available: true, Status: "confirmed"),
            ["late"] = new()
        };
        var snapshot = new SessionSnapshot(PlaybackState.Streaming, group, MemberVolumes: members);
        Assert.Equal(new[] { "left" }, SystemVolume.Targets(snapshot, 30));
        Assert.Equal(new[] { "left", "right" }, SystemVolume.Targets(snapshot, 80).Order());
        Assert.False(SystemVolume.Ready(snapshot));
        members["late"] = Ready50;
        Assert.True(SystemVolume.Ready(snapshot));
    }

    [Fact]
    public void SettingSurvivesCopyAndCloneAndDefaultsOff()
    {
        Assert.False(new AppSettings().FollowSystemVolume);
        var settings = new AppSettings { FollowSystemVolume = true };
        Assert.True(settings.Clone().FollowSystemVolume);
        var copy = new AppSettings(); copy.CopyFrom(settings);
        Assert.True(copy.FollowSystemVolume);
    }
}
