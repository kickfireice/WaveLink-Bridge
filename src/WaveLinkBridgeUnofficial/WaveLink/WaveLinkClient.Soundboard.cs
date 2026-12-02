using System.Text.Json;
using System.Text.Json.Nodes;

namespace WaveLinkBridgeUnofficial.WaveLink;

/// <summary>
/// Wave Link Soundboard. The wire shapes are the ones Elgato's own Stream Deck plugin
/// (com.elgato.wave-link 3.5) uses against Wave Link 3.5:
/// <list type="bullet">
/// <item><c>getSounds</c> → <c>{ sounds: [{ id, friendlyName, categoryId?, isPlaying, progress, image? }] }</c></item>
/// <item><c>getSoundCategories</c> → <c>{ categories: [{ id, name }] }</c></item>
/// <item><c>triggerSound { id }</c> - plays per the sound's own playback mode (Play/Stop, Restart, Multi, Loop),
/// which is set in Wave Link, so a second press of a Play/Stop sound stops it.</item>
/// <item><c>triggerRandomSound { scope: "all" | "uncategorized" | "category", categoryId? }</c> → <c>{ id }</c></item>
/// <item>notifications <c>soundsChanged { sounds }</c>, <c>soundChanged { id, ...changed }</c>,
/// <c>soundCategoriesChanged { categories }</c> - not subscription-gated.</item>
/// </list>
/// Sounds are not part of the 2 s poll: the list carries artwork and only changes on those notifications.
/// </summary>
public sealed partial class WaveLinkClient
{
	/// <summary>Category reference meaning every sound.</summary>
	public const string AllSoundsCategory = "all";

	/// <summary>Category reference meaning the sounds without a category.</summary>
	public const string UncategorizedCategory = "uncategorized";

	private readonly PlaybackEstimator _playback = new();
	private readonly Dictionary<string, string> _lastShufflePick = new(StringComparer.OrdinalIgnoreCase);
	private SoundboardState _soundboard = SoundboardState.Unknown;
	private int _soundRefreshRunning;
	private long _soundUpdates;
	private long _progressUpdates;
	private string? _lastSoundChangedKeys;

	/// <summary>Raised after the Soundboard cache changes; see <see cref="SoundboardChange"/>. Progress
	/// ticks raise it with both flags false. Handlers must never throw; a throwing handler is logged
	/// and dropped.</summary>
	public event Action<SoundboardChange>? SoundboardChanged;

	/// <summary>Cache-only view of one sound for its button: never connects, never throws.</summary>
	public SoundPlayback? GetSoundPlayback(string soundRef)
	{
		lock (_cacheLock)
		{
			var sound = FindSound(_soundboard, soundRef);
			if (sound is null)
			{
				return null;
			}

			var now = DateTimeOffset.UtcNow;
			return sound.IsPlaying
				? new SoundPlayback(sound, _playback.Progress(sound.Id, now), _playback.RemainingSeconds(sound.Id, now), _playback.KnownLength(sound.Id))
				: new SoundPlayback(sound, null, null);
		}
	}

	/// <summary>The sound Wave Link last picked for a shuffle of <paramref name="categoryRef"/>, if any.</summary>
	public string? LastShufflePick(string categoryRef)
	{
		lock (_cacheLock)
		{
			return _lastShufflePick.TryGetValue(categoryRef, out string? id) ? id : null;
		}
	}

	/// <summary>One diagnostics line for the status action.</summary>
	internal string SoundboardStatusLine()
	{
		lock (_cacheLock)
		{
			string support = _soundboard.Supported switch
			{
				true => _soundboard.Sounds.Count + " sounds, " + _soundboard.Categories.Count + " categories",
				false => "not available in this Wave Link",
				null => "not read yet",
			};
			return "Soundboard: " + support + "; sound updates: " + _soundUpdates + " (" + _progressUpdates + " with progress)"
				+ (_lastSoundChangedKeys is null ? "" : "; last soundChanged fields: " + _lastSoundChangedKeys);
		}
	}

	/// <summary>Non-throwing cache read; never connects.</summary>
	public SoundboardState ReadSoundboard()
	{
		lock (_cacheLock)
		{
			return _soundboard;
		}
	}

	/// <summary>Options/browse path: serves the cache, loading it once (on a short grace) when Wave Link
	/// has not been asked yet.</summary>
	public async Task<SoundboardState> GetSoundboardAsync(CancellationToken cancellationToken)
	{
		var current = ReadSoundboard();
		if (current.Supported.HasValue)
		{
			return current;
		}

		await EnsureConnectedAsync(cancellationToken, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		await RefreshSoundsAsync(cancellationToken).ConfigureAwait(false);
		return ReadSoundboard();
	}

	/// <summary>Plays a sound by id (or, for hand-built buttons, by its exact name).</summary>
	public async Task TriggerSoundAsync(string soundRef, CancellationToken cancellationToken)
	{
		await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
		var sound = await ResolveSoundAsync(soundRef, cancellationToken).ConfigureAwait(false);
		await RpcAsync("triggerSound", new JsonObject { ["id"] = sound.Id }, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>Plays a random sound out of <paramref name="categoryRef"/> (<see cref="AllSoundsCategory"/>,
	/// <see cref="UncategorizedCategory"/>, or a category id or name). Wave Link picks the sound.
	/// Returns the id Wave Link played, when it says.</summary>
	public async Task<string?> TriggerRandomSoundAsync(string categoryRef, CancellationToken cancellationToken)
	{
		await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
		var board = await EnsureSoundboardSupportedAsync(cancellationToken).ConfigureAwait(false);

		JsonObject request;
		if (string.Equals(categoryRef, AllSoundsCategory, StringComparison.OrdinalIgnoreCase))
		{
			request = new JsonObject { ["scope"] = "all" };
		}
		else if (string.Equals(categoryRef, UncategorizedCategory, StringComparison.OrdinalIgnoreCase))
		{
			request = new JsonObject { ["scope"] = "uncategorized" };
		}
		else
		{
			var category = FindCategory(board, categoryRef);
			if (category is null)
			{
				await RefreshSoundsAsync(cancellationToken).ConfigureAwait(false);
				category = FindCategory(ReadSoundboard(), categoryRef)
					?? throw new WaveLinkNotFoundException("sound-category", categoryRef);
			}

			request = new JsonObject { ["scope"] = "category", ["categoryId"] = category.Id };
		}

		var result = await RpcAsync("triggerRandomSound", request, cancellationToken).ConfigureAwait(false);
		string? picked = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
			? idEl.GetString()
			: null;
		if (picked is not null)
		{
			lock (_cacheLock)
			{
				_lastShufflePick[categoryRef] = picked;
			}
		}

		return picked;
	}

	/// <summary>Cache-only play state for buttons: null when the sound is unknown or nothing was loaded.</summary>
	public bool? TryGetSoundPlaying(string soundRef)
	{
		lock (_cacheLock)
		{
			return FindSound(_soundboard, soundRef)?.IsPlaying;
		}
	}

	private async Task<SoundState> ResolveSoundAsync(string soundRef, CancellationToken cancellationToken)
	{
		var board = await EnsureSoundboardSupportedAsync(cancellationToken).ConfigureAwait(false);
		var sound = FindSound(board, soundRef);
		if (sound is not null)
		{
			return sound;
		}

		// A sound added in Wave Link since the last list: one fresh read before giving up.
		await RefreshSoundsAsync(cancellationToken).ConfigureAwait(false);
		return FindSound(ReadSoundboard(), soundRef) ?? throw new WaveLinkNotFoundException("sound", soundRef);
	}

	private async Task<SoundboardState> EnsureSoundboardSupportedAsync(CancellationToken cancellationToken)
	{
		var board = ReadSoundboard();
		if (board.Supported != true)
		{
			await RefreshSoundsAsync(cancellationToken).ConfigureAwait(false);
			board = ReadSoundboard();
		}

		return board.Supported == true
			? board
			: throw new WaveLinkNotFoundException("soundboard", "Soundboard");
	}

	private static SoundState? FindSound(SoundboardState board, string soundRef) =>
		board.Sounds.FirstOrDefault(s => string.Equals(s.Id, soundRef, StringComparison.OrdinalIgnoreCase))
		?? board.Sounds.FirstOrDefault(s => string.Equals(s.Name, soundRef, StringComparison.OrdinalIgnoreCase));

	private static SoundCategoryState? FindCategory(SoundboardState board, string categoryRef) =>
		board.Categories.FirstOrDefault(c => string.Equals(c.Id, categoryRef, StringComparison.OrdinalIgnoreCase))
		?? board.Categories.FirstOrDefault(c => string.Equals(c.Name, categoryRef, StringComparison.OrdinalIgnoreCase));

	/// <summary>Reads sounds and categories. A <c>getSounds</c> error means this Wave Link has no
	/// Soundboard; a <c>getSoundCategories</c> error means it has no categories (sounds still work).
	/// Transport failures (not connected, timeout) propagate and leave the cache as it was.</summary>
	private async Task RefreshSoundsAsync(CancellationToken cancellationToken)
	{
		bool supported;
		IReadOnlyList<SoundState> sounds = [];
		try
		{
			sounds = ParseSounds(await RpcAsync("getSounds", null, cancellationToken).ConfigureAwait(false));
			supported = true;
		}
		catch (WaveLinkRpcException ex)
		{
			_logger.Debug(ex, "Wave Link has no Soundboard (getSounds was refused).");
			supported = false;
		}

		bool categoriesSupported = false;
		IReadOnlyList<SoundCategoryState> categories = [];
		if (supported)
		{
			try
			{
				categories = ParseCategories(await RpcAsync("getSoundCategories", null, cancellationToken).ConfigureAwait(false));
				categoriesSupported = true;
			}
			catch (WaveLinkRpcException ex)
			{
				_logger.Debug(ex, "Wave Link has no Soundboard categories (getSoundCategories was refused).");
			}
		}

		ApplySoundboard(new SoundboardState(supported, categoriesSupported, sounds, categories));
	}

	private async Task BestEffortRefreshSoundsAsync(CancellationToken cancellationToken)
	{
		if (Interlocked.CompareExchange(ref _soundRefreshRunning, 1, 0) != 0)
		{
			return;
		}

		try
		{
			await RefreshSoundsAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch (Exception ex)
		{
			_logger.Debug(ex, "Soundboard refresh failed; the cached sounds stay as-is.");
		}
		finally
		{
			Interlocked.Exchange(ref _soundRefreshRunning, 0);
		}
	}

	private void ApplySoundboard(SoundboardState next)
	{
		bool layoutChanged;
		bool playStateChanged;
		lock (_cacheLock)
		{
			layoutChanged = !SameLayout(_soundboard, next);
			var before = _soundboard.Sounds.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First().IsPlaying, StringComparer.OrdinalIgnoreCase);
			playStateChanged = next.Sounds.Any(s => before.TryGetValue(s.Id, out bool was) ? was != s.IsPlaying : s.IsPlaying)
				|| before.Any(b => b.Value && next.Sounds.All(s => !string.Equals(s.Id, b.Key, StringComparison.OrdinalIgnoreCase)));
			_soundboard = next;
			var now = DateTimeOffset.UtcNow;
			foreach (var sound in next.Sounds)
			{
				_playback.Observe(sound.Id, sound.IsPlaying, sound.Progress, now);
			}
		}

		RaiseSoundboardChanged(new SoundboardChange(layoutChanged, playStateChanged));
	}

	/// <summary>Runs on the receive loop: must never await an RPC. A <c>soundChanged</c> for an id we
	/// do not know schedules a refresh instead (mirrors Elgato's plugin).</summary>
	private bool TryHandleSoundNotification(string method, JsonElement @params)
	{
		switch (method)
		{
			case "soundsChanged":
				ApplySoundboard(ReadSoundboard() with
				{
					Supported = true,
					Sounds = ParseSounds(@params),
				});
				_remember(method);
				return true;

			case "soundCategoriesChanged":
				ApplySoundboard(ReadSoundboard() with
				{
					Supported = true,
					CategoriesSupported = true,
					Categories = ParseCategories(@params),
				});
				_remember(method);
				return true;

			case "soundChanged":
				if (!MergeSound(@params, out var change))
				{
					var token = _shutdown.Token;
					_ = Task.Run(() => BestEffortRefreshSoundsAsync(token), token);
					return true;
				}

				RaiseSoundboardChanged(change);
				return true;

			default:
				return false;
		}
	}

	/// <summary>Applies a partial <c>soundChanged</c>. False when the id is not in the cache.</summary>
	private bool MergeSound(JsonElement @params, out SoundboardChange change)
	{
		change = default;
		if (!@params.TryGetProperty("id", out var idEl) || idEl.GetString() is not { } id)
		{
			return true;
		}

		lock (_cacheLock)
		{
			_soundUpdates++;
			_lastSoundChangedKeys = string.Join(",", @params.EnumerateObject().Select(p => p.Name));
			var list = _soundboard.Sounds.ToList();
			int index = list.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
			if (index < 0)
			{
				return false;
			}

			var existing = list[index];
			var updated = existing with
			{
				Name = @params.TryGetProperty("friendlyName", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
					? nameEl.GetString()!
					: existing.Name,
				CategoryId = @params.TryGetProperty("categoryId", out var categoryEl)
					? categoryEl.ValueKind == JsonValueKind.String ? categoryEl.GetString() : null
					: existing.CategoryId,
				IsPlaying = @params.TryGetProperty("isPlaying", out var playingEl) && playingEl.ValueKind is JsonValueKind.True or JsonValueKind.False
					? playingEl.GetBoolean()
					: existing.IsPlaying,
				Progress = ReadProgress(@params) ?? existing.Progress,
			};

			bool hasProgress = ReadProgress(@params).HasValue;
			if (hasProgress)
			{
				_progressUpdates++;
			}

			change = new SoundboardChange(
				updated.Name != existing.Name || updated.CategoryId != existing.CategoryId,
				updated.IsPlaying != existing.IsPlaying);
			list[index] = updated;
			_soundboard = _soundboard with { Sounds = list };
			_playback.Observe(updated.Id, updated.IsPlaying, hasProgress ? updated.Progress : null, DateTimeOffset.UtcNow);
			return true;
		}
	}

	private void RaiseSoundboardChanged(SoundboardChange change)
	{
		try
		{
			SoundboardChanged?.Invoke(change);
		}
		catch (Exception ex)
		{
			_logger.Debug(ex, "A Soundboard change handler failed and was dropped.");
		}
	}

	private static bool SameLayout(SoundboardState a, SoundboardState b) =>
		a.Supported == b.Supported
		&& a.CategoriesSupported == b.CategoriesSupported
		&& a.Sounds.Select(s => (s.Id, s.Name, s.CategoryId)).SequenceEqual(b.Sounds.Select(s => (s.Id, s.Name, s.CategoryId)))
		&& a.Categories.SequenceEqual(b.Categories);

	internal static IReadOnlyList<SoundState> ParseSounds(JsonElement result)
	{
		if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("sounds", out var sounds) || sounds.ValueKind != JsonValueKind.Array)
		{
			return [];
		}

		var list = new List<SoundState>();
		foreach (var sound in sounds.EnumerateArray())
		{
			if (sound.ValueKind != JsonValueKind.Object || !sound.TryGetProperty("id", out var idEl) || idEl.GetString() is not { } id)
			{
				continue;
			}

			list.Add(new SoundState(
				id,
				sound.TryGetProperty("friendlyName", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() ?? id : id,
				sound.TryGetProperty("categoryId", out var categoryEl) && categoryEl.ValueKind == JsonValueKind.String ? categoryEl.GetString() : null,
				sound.TryGetProperty("isPlaying", out var playingEl) && playingEl.ValueKind == JsonValueKind.True,
				ReadProgress(sound)));
		}

		return list;
	}

	private static double? ReadProgress(JsonElement element) =>
		element.TryGetProperty("progress", out var progressEl) && progressEl.ValueKind == JsonValueKind.Number
			? progressEl.GetDouble()
			: null;

	internal static IReadOnlyList<SoundCategoryState> ParseCategories(JsonElement result)
	{
		if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("categories", out var categories) || categories.ValueKind != JsonValueKind.Array)
		{
			return [];
		}

		var list = new List<SoundCategoryState>();
		foreach (var category in categories.EnumerateArray())
		{
			if (category.ValueKind != JsonValueKind.Object || !category.TryGetProperty("id", out var idEl) || idEl.GetString() is not { } id)
			{
				continue;
			}

			list.Add(new SoundCategoryState(
				id,
				category.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() ?? id : id));
		}

		return list;
	}
}
