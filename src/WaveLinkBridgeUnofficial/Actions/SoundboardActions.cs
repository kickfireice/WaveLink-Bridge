using System.Collections.Concurrent;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using Serilog;
using WaveLinkBridgeUnofficial.Rendering;
using WaveLinkBridgeUnofficial.WaveLink;

namespace WaveLinkBridgeUnofficial.Actions;

/// <summary>Plays a Wave Link Soundboard sound, or a random one out of a category ("Shuffle") - the
/// same two modes as Elgato's Stream Deck Soundboard action. What a press does to a sound that is
/// already playing (stop, restart, overlap, loop) is the sound's playback mode in Wave Link.
/// As an icon provider it draws the button: the sound's title, and while it plays a remaining-time
/// counter and progress bar (see <see cref="SoundButtonRenderer"/>).</summary>
internal sealed class PlaySoundAction(WaveLinkClient client, ILogger logger)
	: WaveLinkActionBase(client, logger), IActionDefinition, IDynamicOptionsActionDefinition, IStateProviderActionDefinition,
		IIconProviderActionDefinition
{
	private const string PngMediaType = "image/png";
	private const int MaxCachedIcons = 256;

	/// <summary>Rendered images by version: GetActionIconAsync renders, GetActionIconContentAsync serves.</summary>
	private readonly ConcurrentDictionary<string, byte[]> _icons = new(StringComparer.Ordinal);

	public const string ActionId = "play-sound";

	public const string PlayingStateId = "playing";

	public const string StoppedStateId = "stopped";

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.PlaySound.Name();

	public LocalizedText Description => Strings.Actions.PlaySound.Description();

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Choice(SoundModeParameter, SoundModeOptions(),
			label: Strings.Fields.SoundMode.Label(),
			description: Strings.Fields.SoundMode.Description(),
			defaultValue: PlayMode,
			required: true),
		Dynamic(SoundParameter, Strings.Fields.Sound.Label(), Strings.Fields.Sound.Description(), required: false),
		Dynamic(SoundCategoryParameter, Strings.Fields.SoundCategory.Label(), Strings.Fields.SoundCategory.Description(), required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public TimeSpan StatePollInterval => TimeSpan.FromSeconds(1);

	/// <summary>The host's minimum; the counter ticks once a second.</summary>
	public TimeSpan IconPollInterval => TimeSpan.FromSeconds(1);

	/// <summary>Cache-only, never connects, never throws. Null (the button's own icon) until Wave Link
	/// has been read, and for a sound Wave Link does not have.</summary>
	public Task<ActionIconSnapshot?> GetActionIconAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
	{
		try
		{
			var face = FaceFor(parameters);
			if (face is null)
			{
				return Task.FromResult<ActionIconSnapshot?>(null);
			}

			string version = face.Version;
			if (!_icons.ContainsKey(version))
			{
				if (_icons.Count >= MaxCachedIcons)
				{
					_icons.Clear();
				}

				_icons[version] = SoundButtonRenderer.Render(face);
			}

			return Task.FromResult<ActionIconSnapshot?>(new ActionIconSnapshot { Version = version, MediaType = PngMediaType });
		}
		catch (Exception ex)
		{
			Logger.Debug(ex, "Soundboard button icon could not be drawn.");
			return Task.FromResult<ActionIconSnapshot?>(null);
		}
	}

	/// <summary>Null when that version has moved on; the host keeps the image it holds.</summary>
	public Task<ActionIconContent?> GetActionIconContentAsync(IReadOnlyDictionary<string, object?> parameters, string version, CancellationToken cancellationToken) =>
		Task.FromResult(_icons.TryGetValue(version, out byte[]? png) ? new ActionIconContent(png, PngMediaType) : null);

	private SoundButtonFace? FaceFor(IReadOnlyDictionary<string, object?> parameters)
	{
		var board = Client.ReadSoundboard();
		if (board.Supported != true)
		{
			return null;
		}

		if (IsShuffle(parameters.GetValueOrDefault(SoundModeParameter)))
		{
			string category = parameters.GetValueOrDefault(SoundCategoryParameter) is string { Length: > 0 } c ? c : WaveLinkClient.AllSoundsCategory;
			string title = string.Equals(category, WaveLinkClient.AllSoundsCategory, StringComparison.OrdinalIgnoreCase)
				? Text(Strings.Fields.SoundCategory.All(), "All sounds")
				: string.Equals(category, WaveLinkClient.UncategorizedCategory, StringComparison.OrdinalIgnoreCase)
					? Text(Strings.Fields.SoundCategory.Uncategorized(), "Uncategorized")
					: board.Categories.FirstOrDefault(k => string.Equals(k.Id, category, StringComparison.OrdinalIgnoreCase)
						|| string.Equals(k.Name, category, StringComparison.OrdinalIgnoreCase))?.Name ?? category;
			var picked = Client.LastShufflePick(category) is { } id ? Client.GetSoundPlayback(id) : null;
			return picked is { Sound.IsPlaying: true }
				? new SoundButtonFace(title, true, Seconds(picked.RemainingSeconds), picked.Progress)
				: new SoundButtonFace(title, false, null, null);
		}

		if (parameters.GetValueOrDefault(SoundParameter) is not string { Length: > 0 } sound
			|| Client.GetSoundPlayback(sound) is not { } playback)
		{
			return null;
		}

		return new SoundButtonFace(playback.Sound.Name, playback.Sound.IsPlaying, Seconds(playback.RemainingSeconds), playback.Progress);
	}

	/// <summary>Text drawn into a PNG is not localized by the host, so it is resolved here from the
	/// plugin's own catalog (its default culture: the plugin ships one language).</summary>
	private static string Text(LocalizedString text, string fallback) =>
		Strings.LocalizationCatalog.TryGetTemplate(Strings.LocalizationCatalog.DefaultCulture, text.Key.ToString(), out string? template)
			&& !string.IsNullOrEmpty(template)
			? template
			: fallback;

	private static TimeSpan? Seconds(double? seconds) => seconds.HasValue ? TimeSpan.FromSeconds(seconds.Value) : null;

	public IActionExecutor CreateExecutor() => new Executor(Client, Logger);

	/// <summary>Playing vs stopped for a "Play" button, from cache only: never connects, never throws.
	/// Null for shuffle buttons (no single sound to follow) and for sounds never seen.</summary>
	public Task<ActionStateSnapshot?> GetActionStateAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
	{
		try
		{
			if (IsShuffle(parameters.GetValueOrDefault(SoundModeParameter)) || parameters.GetValueOrDefault(SoundParameter) is not string { Length: > 0 } sound)
			{
				return Task.FromResult<ActionStateSnapshot?>(null);
			}

			bool? playing = Client.TryGetSoundPlaying(sound);
			if (playing is null && Client.ReadSoundboard().Supported is null)
			{
				return Task.FromResult<ActionStateSnapshot?>(null);
			}

			string active = playing switch
			{
				true => PlayingStateId,
				false => StoppedStateId,
				null => WaveLinkClient.UnavailableStateId,
			};
			return Task.FromResult<ActionStateSnapshot?>(new ActionStateSnapshot(PlayStates(), active));
		}
		catch
		{
			return Task.FromResult<ActionStateSnapshot?>(null);
		}
	}

	public async Task<DynamicOptionsResult> GetDynamicOptionsAsync(DynamicOptionsContext context, CancellationToken cancellationToken)
	{
		SoundboardState board;
		try
		{
			board = await Client.GetSoundboardAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (WaveLinkNotConnectedException)
		{
			return OptionsError(Strings.Errors.WaveLinkNotRunning());
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Logger.Debug(ex, "Soundboard options could not be loaded.");
			return OptionsError(Strings.Errors.OptionsFailed());
		}

		if (board.Supported == false)
		{
			return OptionsError(Strings.Errors.SoundboardUnsupported());
		}

		return context.ParameterName switch
		{
			SoundParameter => Options(SoundOptions(board)),
			SoundCategoryParameter => Options(CategoryOptions(board)),
			_ => OptionsError(Strings.Errors.UnknownParameter(context.ParameterName)),
		};
	}

	private static IReadOnlyList<ActionParameterOption> SoundOptions(SoundboardState board) =>
		[.. board.Sounds.Select(s => new ActionParameterOption
		{
			Value = s.Id,
			Label = board.Categories.FirstOrDefault(c => c.Id == s.CategoryId) is { } category
				? s.Name + " (" + category.Name + ")"
				: s.Name,
		})];

	private static List<ActionParameterOption> CategoryOptions(SoundboardState board)
	{
		var options = new List<ActionParameterOption>
		{
			new() { Value = WaveLinkClient.AllSoundsCategory, Label = Strings.Fields.SoundCategory.All() },
		};

		// Same rule as Elgato's plugin: "uncategorized" only means something once a category exists.
		if (board.Categories.Count > 0)
		{
			options.Add(new ActionParameterOption { Value = WaveLinkClient.UncategorizedCategory, Label = Strings.Fields.SoundCategory.Uncategorized() });
		}

		options.AddRange(board.Categories.Select(c => new ActionParameterOption { Value = c.Id, Label = c.Name }));
		return options;
	}

	private static IReadOnlyList<ActionParameterOption> SoundModeOptions() =>
	[
		new() { Value = PlayMode, Label = Strings.Fields.SoundMode.Play() },
		new() { Value = ShuffleMode, Label = Strings.Fields.SoundMode.Shuffle() },
	];

	/// <summary>Labels come from <see cref="MacroDeckStrings.States"/>, like the mute trio.</summary>
	private static IReadOnlyList<ActionStateDefinition> PlayStates() =>
	[
		new ActionStateDefinition(PlayingStateId, MacroDeckStrings.States.Active()),
		new ActionStateDefinition(StoppedStateId, MacroDeckStrings.States.Inactive()),
		new ActionStateDefinition(WaveLinkClient.UnavailableStateId, MacroDeckStrings.States.Unavailable()),
	];

	private static bool IsShuffle(object? soundMode) =>
		string.Equals(soundMode as string, ShuffleMode, StringComparison.OrdinalIgnoreCase);

	private sealed class Executor(WaveLinkClient client, ILogger logger) : WaveLinkActionBase(client, logger), IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			try
			{
				if (IsShuffle(context.Parameters.GetValueOrDefault(SoundModeParameter)))
				{
					string category = context.Parameters.GetValueOrDefault(SoundCategoryParameter) is string { Length: > 0 } c
						? c
						: WaveLinkClient.AllSoundsCategory;
					await Client.TriggerRandomSoundAsync(category, context.CancellationToken).ConfigureAwait(false);
					return ActionResult.Success();
				}

				if (context.Parameters.GetValueOrDefault(SoundParameter) is not string { Length: > 0 } sound)
				{
					return ActionResult.Failed(ActionErrorCodes.InvalidParameter,
						MacroDeckStrings.Validation.Required(Strings.Fields.Sound.Label()));
				}

				await Client.TriggerSoundAsync(sound, context.CancellationToken).ConfigureAwait(false);
				return ActionResult.Success();
			}
			catch (Exception ex)
			{
				return FailSend(ex);
			}
		}
	}
}
