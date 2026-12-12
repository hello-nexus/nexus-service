using System.Text.Json;
using Nexus.Service.Models.Activity;
using Nexus.Service.Serialization;
using Xunit;

namespace Nexus.Service.Tests.Audio;

/// <summary>
/// The audioMixer.snapshot helper can outlive a service update: a payload
/// from an older helper build predates DeviceIds/OnDefault. Deserializing it
/// must still surface the strip (OnDefault true), not silently hide it from
/// the default-output-filtered mixer.
/// </summary>
public class AudioSessionDtoSerializationTests
{
    private const string OldHelperJson = """
        [
            { "id": "spotify", "name": "Spotify", "volume": 0.8, "muted": false, "peak": 0, "active": true }
        ]
        """;

    [Fact]
    public void MissingOnDefaultAndDeviceIdsFallBackToShowingTheStrip()
    {
        var sessions = JsonSerializer.Deserialize(OldHelperJson, AppJsonContext.Default.ListAudioSessionDto);

        var strip = Assert.Single(sessions!);
        Assert.Equal("spotify", strip.Id);
        Assert.True(strip.OnDefault);
        Assert.Empty(strip.DeviceIds);
        Assert.Null(strip.DefaultVolume);
    }

    [Fact]
    public void ExplicitFieldsRoundTrip()
    {
        var strip = new AudioSessionDto
        {
            Id = "spotify",
            Name = "Spotify",
            Volume = 0.8,
            DefaultVolume = 0.35,
            OnDefault = false,
            DeviceIds = { "endpoint-a", "endpoint-b" },
        };

        var json = JsonSerializer.Serialize(strip, AppJsonContext.Default.AudioSessionDto);
        var roundTripped = JsonSerializer.Deserialize(json, AppJsonContext.Default.AudioSessionDto);

        Assert.False(roundTripped!.OnDefault);
        Assert.Equal(0.35, roundTripped.DefaultVolume);
        Assert.Equal(new[] { "endpoint-a", "endpoint-b" }, roundTripped.DeviceIds);
    }

    [Fact]
    public void NullDefaultVolumeIsOmittedAndRoundTripsAsNull()
    {
        var strip = new AudioSessionDto
        {
            Id = "spotify",
            Name = "Spotify",
            Volume = 0.8,
            DefaultVolume = null,
            OnDefault = false,
        };

        var json = JsonSerializer.Serialize(strip, AppJsonContext.Default.AudioSessionDto);
        Assert.DoesNotContain("defaultVolume", json);

        var roundTripped = JsonSerializer.Deserialize(json, AppJsonContext.Default.AudioSessionDto);
        Assert.Null(roundTripped!.DefaultVolume);
    }

    [Fact]
    public void SnapshotPayloadWithoutDefaultEndpointIdDeserializesEmpty()
    {
        const string json = """
            {
                "sessions": [
                    { "id": "spotify", "name": "Spotify", "volume": 0.8, "muted": false, "peak": 0, "active": true }
                ]
            }
            """;

        var payload = JsonSerializer.Deserialize(json, AppJsonContext.Default.AudioMixerSnapshotPayload);

        Assert.NotNull(payload);
        Assert.Equal("", payload!.DefaultEndpointId);
        var strip = Assert.Single(payload.Sessions);
        Assert.True(strip.OnDefault);
        Assert.Null(strip.DefaultVolume);
    }

    [Fact]
    public void SnapshotPayloadWithNullDefaultEndpointIdDeserializesEmpty()
    {
        const string json = """
            {
                "defaultEndpointId": null,
                "sessions": [
                    { "id": "spotify", "name": "Spotify", "volume": 0.8, "defaultVolume": 0.4, "muted": false, "peak": 0, "active": true }
                ]
            }
            """;

        var payload = JsonSerializer.Deserialize(json, AppJsonContext.Default.AudioMixerSnapshotPayload);

        Assert.NotNull(payload);
        Assert.Equal("", payload!.DefaultEndpointId);
        var strip = Assert.Single(payload.Sessions);
        Assert.Equal(0.4, strip.DefaultVolume);
    }

    [Fact]
    public void SnapshotPayloadRoundTripsDefaultEndpointIdAndDefaultVolume()
    {
        var payload = new Nexus.Service.Helper.Domains.AudioMixerSnapshotPayload
        {
            DefaultEndpointId = "endpoint-a",
            Sessions =
            {
                new AudioSessionDto { Id = "spotify", Name = "Spotify", Volume = 0.9, DefaultVolume = 0.45, OnDefault = true },
            },
        };

        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.AudioMixerSnapshotPayload);
        var roundTripped = JsonSerializer.Deserialize(json, AppJsonContext.Default.AudioMixerSnapshotPayload);

        Assert.Equal("endpoint-a", roundTripped!.DefaultEndpointId);
        Assert.Equal(0.45, Assert.Single(roundTripped.Sessions).DefaultVolume);
    }
}
