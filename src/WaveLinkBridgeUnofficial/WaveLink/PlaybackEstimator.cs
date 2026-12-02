namespace WaveLinkBridgeUnofficial.WaveLink;

/// <summary>
/// Remaining-time estimate for Soundboard sounds. Wave Link reports playback only as <c>progress</c>
/// (0..1, the value Elgato's plugin draws its progress ring from) - no duration - so the length is
/// learned, two ways:
/// <list type="bullet">
/// <item>from the progress rate: progress gained over wall time since the sound started. This is the
/// precise one, and wins whenever Wave Link sends progress.</item>
/// <item>from start to stop: how long a play lasted. Wave Link builds that send no progress at all
/// still say when a sound starts and stops, so after one play to the end the length is known. A play
/// stopped early is shorter than the sound, so the longest play seen is kept.</item>
/// </list>
/// A sound's length is remembered, so its next play counts down from the start. A progress drop
/// (restart, loop) starts a new measurement. Not thread-safe; the client calls it under its cache lock.
/// </summary>
public sealed class PlaybackEstimator
{
	/// <summary>Shortest window a rate is measured over, so one jittery update cannot skew it.</summary>
	private static readonly TimeSpan MinimumWindow = TimeSpan.FromMilliseconds(500);

	/// <summary>Plays shorter than this are taken as a double press, not as the sound's length.</summary>
	private static readonly TimeSpan MinimumPlay = TimeSpan.FromMilliseconds(200);

	private const double MinimumProgressGain = 0.005;

	private readonly Dictionary<string, Track> _tracks = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, double> _measuredSeconds = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, double> _playedSeconds = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>Feeds one observation. <paramref name="progress"/> may be null when Wave Link only
	/// reported a play-state change.</summary>
	public void Observe(string soundId, bool isPlaying, double? progress, DateTimeOffset now)
	{
		if (!isPlaying)
		{
			if (_tracks.Remove(soundId, out var ended) && !ended.SawProgress)
			{
				var played = now - ended.StartedAt;
				if (played >= MinimumPlay)
				{
					_playedSeconds[soundId] = Math.Max(played.TotalSeconds, _playedSeconds.GetValueOrDefault(soundId));
				}
			}

			return;
		}

		double p = Math.Clamp(progress ?? (_tracks.TryGetValue(soundId, out var current) ? current.LastProgress : 0), 0, 1);
		if (!_tracks.TryGetValue(soundId, out var track) || p < track.LastProgress - 0.01)
		{
			_tracks[soundId] = new Track(now, p, now, p) { SawProgress = progress is > 0 };
			return;
		}

		if (progress is > 0)
		{
			track.SawProgress = true;
		}

		track.LastAt = now;
		track.LastProgress = p;
		var window = now - track.AnchorAt;
		double gained = p - track.AnchorProgress;
		if (window >= MinimumWindow && gained >= MinimumProgressGain)
		{
			_measuredSeconds[soundId] = window.TotalSeconds / gained;
		}
	}

	/// <summary>Seconds left, extrapolated to <paramref name="now"/>; null when the sound is not playing
	/// or its length is not known yet.</summary>
	public double? RemainingSeconds(string soundId, DateTimeOffset now)
	{
		if (!_tracks.ContainsKey(soundId) || KnownLength(soundId) is not { } length)
		{
			return null;
		}

		return Math.Max(0, (1 - Progress(soundId, now)!.Value) * length);
	}

	/// <summary>Progress extrapolated to <paramref name="now"/>, or the last reported value when the
	/// length is unknown; null when not playing.</summary>
	public double? Progress(string soundId, DateTimeOffset now)
	{
		if (!_tracks.TryGetValue(soundId, out var track))
		{
			return null;
		}

		if (KnownLength(soundId) is not { } length)
		{
			return track.LastProgress;
		}

		// Without progress updates, LastAt is when the play started, so this is elapsed / length.
		return Math.Min(1, track.LastProgress + (Math.Max(0, (now - track.LastAt).TotalSeconds) / length));
	}

	/// <summary>Length in seconds, when known: measured from progress, else the longest play seen.</summary>
	public double? KnownLength(string soundId) =>
		_measuredSeconds.TryGetValue(soundId, out double measured) && measured > 0 ? measured
		: _playedSeconds.TryGetValue(soundId, out double played) && played > 0 ? played
		: null;

	private sealed class Track(DateTimeOffset anchorAt, double anchorProgress, DateTimeOffset lastAt, double lastProgress)
	{
		public DateTimeOffset StartedAt { get; } = anchorAt;

		public DateTimeOffset AnchorAt { get; } = anchorAt;

		public double AnchorProgress { get; } = anchorProgress;

		public DateTimeOffset LastAt { get; set; } = lastAt;

		public double LastProgress { get; set; } = lastProgress;

		/// <summary>Wave Link sent real progress for this play, so the rate measurement is used and the
		/// play's wall time is not.</summary>
		public bool SawProgress { get; set; }
	}
}
