using System.Text.Json;
using MacroDeck.Plugin.Protocol.Handshake;
using MacroDeck.Sdk.Profiles;
using MacroDeck.Sdk.Widgets;
using WaveLinkBridgeUnofficial.WaveLink;

namespace WaveLinkBridgeUnofficial;

/// <summary>
/// The Soundboard as a ready-made virtual profile: one Action Button per Wave Link Soundboard sound,
/// in Wave Link's order, labelled with the sound's name. Nothing to configure - the profile follows the
/// Soundboard as sounds are added, renamed or removed. A press plays the sound exactly like the
/// <see cref="Actions.PlaySoundAction"/> does. Users who want sounds on their own profiles (mixed with
/// other buttons, with their own styling) use that action instead: virtual profiles are read-only.
/// </summary>
public sealed partial class PluginIntegration
{
	public const string SoundboardProfileId = "soundboard";

	public const string SoundboardFolderId = "sounds";

	/// <summary>Grid width of the Soundboard profile; rows grow with the number of sounds.</summary>
	public const int SoundboardColumns = 5;

	private const string ShortPress = "onShortPress";

	public string ProviderName => "WaveLink";

	/// <summary>Read by the host every time it lists profiles or opens the folder, so it is built from
	/// the cache on each call. No profile at all until Wave Link has confirmed it has a Soundboard.</summary>
	public IReadOnlyList<VirtualProfileDescriptor> GetProfiles()
	{
		var board = _client.ReadSoundboard();
		if (board.Supported != true)
		{
			return [];
		}

		var buttons = SoundButtons(board);
		var widgets = buttons
			.Select((button, index) => new VirtualWidgetDescriptor(
				button.WidgetId,
				"ActionButton",
				PositionX: index % SoundboardColumns,
				PositionY: index / SoundboardColumns,
				Data: JsonSerializer.Serialize(new Dictionary<string, string> { ["label"] = button.Sound.Name })))
			.ToList();

		int rows = Math.Max(1, (buttons.Count + SoundboardColumns - 1) / SoundboardColumns);
		return
		[
			new VirtualProfileDescriptor(
				SoundboardProfileId,
				"Wave Link Soundboard",
				ProfileLayout.Grid(rows, SoundboardColumns, true),
				[new VirtualFolderDescriptor(SoundboardFolderId, "Sounds", widgets)]),
		];
	}

	/// <summary>Fire-and-forget on the host side, so failures are logged, never thrown.</summary>
	public async Task HandleWidgetInteractionAsync(string profileId, string folderId, string widgetId, WidgetInteraction interaction)
	{
		if (!string.Equals(profileId, SoundboardProfileId, StringComparison.Ordinal)
			|| !string.Equals(interaction.TriggerType, ShortPress, StringComparison.Ordinal))
		{
			return;
		}

		var button = SoundButtons(_client.ReadSoundboard())
			.FirstOrDefault(b => string.Equals(b.WidgetId, widgetId, StringComparison.Ordinal));
		if (button is null)
		{
			_logger.Debug("Soundboard button {WidgetId} no longer maps to a sound.", widgetId);
			return;
		}

		try
		{
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
			await _client.TriggerSoundAsync(button.Sound.Id, timeout.Token).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "Playing Soundboard sound {Sound} failed.", button.Sound.Name);
		}
	}

	private void OnSoundboardChanged(SoundboardChange change)
	{
		// Progress ticks change neither the profile nor a button's play state: the 1 s icon poll draws
		// the counter. Starts, stops and renames are pushed so a button reacts at once.
		if (change.LayoutChanged)
		{
			_catalogNotifier?.CatalogChanged(CapabilityKinds.VirtualProfiles, reason: "soundboard changed");
		}

		if (change.LayoutChanged || change.PlayStateChanged)
		{
			_ = InvalidateSoundIconsAsync();
		}
	}

	private async Task InvalidateSoundIconsAsync()
	{
		IWidgetApi? widgets;
		lock (_sync)
		{
			widgets = _widgets;
		}

		if (widgets is null)
		{
			return;
		}

		try
		{
			await widgets.InvalidateIconAsync(WaveLinkBridgeUnofficial.Actions.PlaySoundAction.ActionId).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.Debug(ex, "Soundboard icon invalidation was not delivered; the icon poll catches up.");
		}
	}

	/// <summary>Deterministic widget ids, so GetProfiles and HandleWidgetInteractionAsync agree. Wave Link
	/// sound ids are GUIDs; ids are kept to the lowercase-and-dashes grammar and never contain "::".</summary>
	internal static IReadOnlyList<SoundButton> SoundButtons(SoundboardState board)
	{
		var buttons = new List<SoundButton>(board.Sounds.Count);
		var taken = new HashSet<string>(StringComparer.Ordinal);
		foreach (var sound in board.Sounds)
		{
			string candidate = "sound-" + SanitizeId(sound.Id);
			string id = candidate;
			int suffix = 2;
			while (!taken.Add(id))
			{
				id = candidate + "-" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
				suffix++;
			}

			buttons.Add(new SoundButton(id, sound));
		}

		return buttons;
	}

	private static string SanitizeId(string raw)
	{
		var builder = new System.Text.StringBuilder(raw.Length);
		bool lastDash = false;
		foreach (char c in raw.ToLowerInvariant())
		{
			if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
			{
				builder.Append(c);
				lastDash = false;
			}
			else if (!lastDash)
			{
				builder.Append('-');
				lastDash = true;
			}
		}

		string sanitized = builder.ToString().Trim('-');
		return sanitized.Length > 0 ? sanitized : "x";
	}

	internal sealed record SoundButton(string WidgetId, SoundState Sound);
}
