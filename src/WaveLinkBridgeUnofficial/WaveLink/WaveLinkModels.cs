namespace WaveLinkBridgeUnofficial.WaveLink;

/// <summary>How a mute-style action resolves the target state.</summary>
public enum MuteMode
{
	Toggle,
	Mute,
	Unmute,
	Leave,
}

/// <summary>How an effect-style action resolves the target state.</summary>
public enum FxMode
{
	Toggle,
	Enable,
	Disable,
}

/// <summary>One per-mix send of a channel. Wave Link builds disagree on the key (<c>id</c> vs
/// <c>mixId</c>); both are accepted on read and both are sent on write.</summary>
public sealed record ChannelMixState(string MixId, double? Level, bool? IsMuted);

public sealed record EffectState(string Id, string Name, bool IsEnabled);

public sealed record ChannelState(
	string Id,
	string Name,
	string Type,
	double? Level,
	bool? IsMuted,
	IReadOnlyList<ChannelMixState> Mixes,
	IReadOnlyList<EffectState> Effects);

public sealed record MixState(string Id, string Name, double? Level, bool? IsMuted);

public sealed record InputEntry(
	string DeviceId,
	string DeviceName,
	string InputId,
	string InputName,
	bool? IsMuted,
	double? Gain,
	double? MicPcMix,
	IReadOnlyList<EffectState> Effects);

public sealed record OutputEntry(
	string DeviceId,
	string DeviceName,
	string OutputId,
	string OutputName,
	double? Level,
	bool? IsMuted,
	string? MixId);

public sealed record Snapshot(
	IReadOnlyList<ChannelState> Channels,
	IReadOnlyList<MixState> Mixes,
	IReadOnlyList<InputEntry> Inputs,
	IReadOnlyList<OutputEntry> Outputs,
	string? MainOutputDeviceId,
	string? MainOutputId,
	string? AppVersion,
	DateTimeOffset TakenAt);

/// <summary>Last-known channel for catalog binding: id, display name, and mix ids.</summary>
public sealed record KnownChannel(string Id, string Name, IReadOnlyList<string> MixIds);

/// <summary>One Wave Link Soundboard sound (<c>getSounds</c>). <c>CategoryId</c> is null for a sound
/// without a category. <c>Progress</c> is Wave Link's 0..1 playback position, when it sent one.
/// Artwork is deliberately not kept: it is not needed to trigger a sound.</summary>
public sealed record SoundState(string Id, string Name, string? CategoryId, bool IsPlaying, double? Progress = null);

/// <summary>What a Soundboard button shows: the sound, and while it plays, progress and the remaining
/// time (null until the sound's length has been measured, see <see cref="PlaybackEstimator"/>).</summary>
public sealed record SoundPlayback(SoundState Sound, double? Progress, double? RemainingSeconds, double? LengthSeconds = null);

/// <summary>What a Soundboard change touched: the list a profile/dropdown shows, and/or play state.</summary>
public readonly record struct SoundboardChange(bool LayoutChanged, bool PlayStateChanged);

/// <summary>One Soundboard category (<c>getSoundCategories</c>).</summary>
public sealed record SoundCategoryState(string Id, string Name);

/// <summary>Soundboard cache. <c>Supported</c> is null until Wave Link has been asked, false when it
/// answered <c>getSounds</c> with an error (a Wave Link build without the Soundboard).
/// <c>CategoriesSupported</c> likewise for <c>getSoundCategories</c> (needed for shuffle by category).</summary>
public sealed record SoundboardState(
	bool? Supported,
	bool CategoriesSupported,
	IReadOnlyList<SoundState> Sounds,
	IReadOnlyList<SoundCategoryState> Categories)
{
	public static SoundboardState Unknown { get; } = new(null, false, [], []);
}
