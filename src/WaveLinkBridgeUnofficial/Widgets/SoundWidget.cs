using System.Text.Json;
using MacroDeck.Localization;
using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Config.Options;
using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Model.Events;
using MacroDeck.Ui.Model.Nodes;
using MacroDeck.Ui.Model.Patches;
using MacroDeck.Ui.Model.References;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Runtime;
using Serilog;
using WaveLinkBridgeUnofficial.WaveLink;

namespace WaveLinkBridgeUnofficial.Widgets;

/// <summary>
/// The "Soundboard sound" widget type: one Wave Link Soundboard sound per tile. Configured with the
/// sound (a dropdown of Wave Link's sounds); the tile shows the sound's name on a #6b6b6b face
/// (changeable in the widget's appearance), plays the sound on press, and while it plays shows the
/// time left and a progress bar.
/// The countdown is a progress reference: the tile is told where the sound is, how long it is and that
/// it is moving, and the reader counts down on its own clock. So the countdown needs no update per
/// second, and only changes when Wave Link reports a start, stop or a correction.
/// </summary>
internal sealed class SoundWidget(WaveLinkClient client, ILogger logger)
{
	public const string LocalTypeId = "sound";

	public const string SoundKey = "sound";

	public const string DefaultBackground = "#6b6b6b";

	public const string DefaultTextColor = "#ffffff";

	/// <summary>The manifest's plugin id plus the local id; the registration result replaces it.</summary>
	private const string FallbackQualifiedTypeId = "com.kickfireice.wavelink-bridge::" + LocalTypeId;

	/// <summary>A new reference is only sent when the one the tile holds is off by more than this.</summary>
	private static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(400);

	private const string DataSchema = """
		{
		  "type": "object",
		  "properties": {
		    "sound": { "type": "string" },
		    "backgroundColor": { "type": "string" },
		    "labelColor": { "type": "string" }
		  }
		}
		""";

	private readonly ILogger _logger = logger.ForContext<SoundWidget>();

	private readonly WaveLinkClient _client = client;

	/// <summary>The qualified id the host gave the type on registration ("plugin::sound"); sessions for
	/// any other widget type are declined.</summary>
	public string? QualifiedTypeId { get; set; }

	public static WidgetTypeDescriptor Descriptor() =>
		new(
			LocalTypeId,
			Strings.Widgets.Sound.Name(),
			Strings.Widgets.Sound.Description(),
			DefaultData: $$"""{"sound":"","backgroundColor":"{{DefaultBackground}}"}""",
			DataSchema: DataSchema,
			HasConfiguration: true,
			Metadata: null!)
		{
			AppearanceProperties = [WidgetAppearanceProperty.BackgroundColor, WidgetAppearanceProperty.LabelColor],
		};

	public static IReadOnlyList<UiSurfaceDeclaration> Surfaces { get; } =
	[
		new UiSurfaceDeclaration { Kind = UiSurfaceKinds.Widget, SessionMode = UiSessionModes.Shared },
		new UiSurfaceDeclaration { Kind = UiSurfaceKinds.Preview, SessionMode = UiSessionModes.Shared },
		new UiSurfaceDeclaration { Kind = UiSurfaceKinds.Config, SessionMode = UiSessionModes.Exclusive },
	];

	/// <summary>Null declines the surface (another plugin's widget type, or an entry point we do not serve).</summary>
	public IUiSession? CreateSession(UiSurface surface)
	{
		var attributes = surface.Attributes ?? new Dictionary<string, JsonElement>();
		switch (surface.Kind)
		{
			case UiSurfaceKinds.Widget or UiSurfaceKinds.Preview
				when IsOurs(attributes, UiWidgetSurfaceAttributes.WidgetType):
			{
				var data = attributes.GetValueOrDefault(UiWidgetSurfaceAttributes.Data);
				bool sample = surface.Kind == UiSurfaceKinds.Preview
					|| (attributes.TryGetValue(UiWidgetSurfaceAttributes.Sample, out var s) && s.ValueKind == JsonValueKind.True);
				return TileSession.Create(this, surface, data, sample);
			}

			case UiSurfaceKinds.Config
				when IsOurs(attributes, UiConfigSurfaceAttributes.WidgetType)
					&& attributes.TryGetValue(UiConfigSurfaceAttributes.EntryPoint, out var entry)
					&& entry.ValueKind == JsonValueKind.String
					&& entry.GetString() == UiConfigEntryPoints.WidgetConfig:
			{
				var data = attributes.GetValueOrDefault(UiConfigSurfaceAttributes.WidgetData);
				return new ViewSession(new UiView(surface, BuildConfiguration(data)));
			}

			default:
				return null;
		}
	}

	private bool IsOurs(IReadOnlyDictionary<string, JsonElement> attributes, string key)
	{
		if (!attributes.TryGetValue(key, out var type) || type.ValueKind != JsonValueKind.String || type.GetString() is not { } id)
		{
			return false;
		}

		// Before registration has answered (a reconnect re-opening tiles), the plugin id from
		// manifest.json is what the host qualifies our local id with.
		return string.Equals(id, QualifiedTypeId ?? FallbackQualifiedTypeId, StringComparison.Ordinal);
	}

	internal static string? ReadString(JsonElement data, string key) =>
		data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;

	private UiWidgetConfiguration BuildConfiguration(JsonElement data)
	{
		var sound = new UiState<string>(ReadString(data, SoundKey) ?? string.Empty);
		var board = _client.ReadSoundboard();
		var options = board.Sounds
			.Select(s => UiOption.Of(s.Id, board.Categories.FirstOrDefault(c => c.Id == s.CategoryId) is { } category
				? LocalizedText.FromLiteral(s.Name + " (" + category.Name + ")")
				: LocalizedText.FromLiteral(s.Name)))
			.ToList();

		// Keep a sound that is configured but not in the list (Wave Link closed, sound deleted) selectable,
		// so opening the editor never silently clears it.
		if (sound.Peek() is { Length: > 0 } current && options.All(o => !string.Equals(o.Value, current, StringComparison.OrdinalIgnoreCase)))
		{
			options.Insert(0, UiOption.Of(current, LocalizedText.FromLiteral(current)));
		}

		return new UiWidgetConfiguration
		{
			Key = "root",
			Properties = new UiWidgetProperties
			{
				Key = "properties",
				Children =
				[
					new UiChoiceInput
					{
						Key = SoundKey,
						Label = Strings.Fields.Sound.Label(),
						Description = options.Count == 0 ? Strings.Widgets.Sound.NoSounds() : Strings.Widgets.Sound.SoundDescription(),
						Options = options,
						AllowsCustomValue = true,
						Required = true,
						Binding = Bind.To(sound),
					},
					UiWidgetAppearance.Section(data, UiWidgetAppearanceFields.BackgroundColor | UiWidgetAppearanceFields.LabelColor, "appearance"),
				],
			},
		};
	}

	/// <summary>What one tile shows. Records compare by value, so an unchanged face sends no patch.</summary>
	internal sealed record Face(string? Name, LocalizedString? Placeholder, bool Playing, UiProgressReference? Position);

	/// <summary>The face for <paramref name="soundRef"/> right now, from the cache: never connects.
	/// <paramref name="held"/> is the position the tile already has; it is kept while still accurate.</summary>
	internal Face FaceFor(string? soundRef, UiProgressReference? held, DateTimeOffset now)
	{
		if (string.IsNullOrEmpty(soundRef))
		{
			return new Face(null, Strings.Widgets.Sound.PickSound(), false, null);
		}

		var playback = _client.GetSoundPlayback(soundRef);
		if (playback is null)
		{
			return _client.ReadSoundboard().Supported is true
				? new Face(null, Strings.Widgets.Sound.NotFound(), false, null)
				: new Face(null, Strings.Widgets.Sound.NotConnected(), false, null);
		}

		if (!playback.Sound.IsPlaying)
		{
			return new Face(playback.Sound.Name, null, false, null);
		}

		UiProgressReference? position = null;
		if (playback.LengthSeconds is { } length && playback.RemainingSeconds is { } remaining)
		{
			long durationMs = (long)Math.Round(length * 1000);
			long positionMs = Math.Clamp((long)Math.Round((length - remaining) * 1000), 0, durationMs);
			position = StillAccurate(held, positionMs, durationMs, now)
				? held
				: UiProgressReference.Advancing(positionMs, now, durationMs);
		}

		return new Face(playback.Sound.Name, null, true, position);
	}

	private static bool StillAccurate(UiProgressReference? held, long positionMs, long durationMs, DateTimeOffset now)
	{
		if (held?.DurationMs is not { } heldDuration || held.Rate is 0)
		{
			return false;
		}

		double predicted = held.PositionMs + ((now - held.Anchor).TotalMilliseconds * (held.Rate ?? 1));
		return Math.Abs(predicted - positionMs) <= Tolerance.TotalMilliseconds
			&& Math.Abs(heldDuration - durationMs) <= Tolerance.TotalMilliseconds;
	}

	private async Task<UiEventOutcome> PlayAsync(string? soundRef, CancellationToken cancellationToken)
	{
		if (string.IsNullOrEmpty(soundRef))
		{
			return UiEventOutcome.Rejected(Strings.Widgets.Sound.PickSound().ToString());
		}

		try
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(TimeSpan.FromSeconds(20));
			await _client.TriggerSoundAsync(soundRef, timeout.Token).ConfigureAwait(false);
			return UiEventOutcome.Accepted;
		}
		catch (WaveLinkNotConnectedException)
		{
			return UiEventOutcome.Rejected(Strings.Widgets.Sound.NotConnected().ToString());
		}
		catch (WaveLinkNotFoundException)
		{
			return UiEventOutcome.Rejected(Strings.Widgets.Sound.NotFound().ToString());
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "Playing Soundboard sound {Sound} from a widget failed.", soundRef);
			return UiEventOutcome.Rejected(ex.Message);
		}
	}

	/// <summary>One tile's session. Follows the Soundboard while open; disposing stops following it.</summary>
	private sealed class TileSession : IUiSession
	{
		private readonly SoundWidget _owner;
		private readonly ViewSession _inner;
		private readonly UiState<Face> _face;
		private readonly string? _soundRef;
		private readonly bool _sample;
		private int _disposed;

		private TileSession(SoundWidget owner, UiSurface surface, JsonElement data, bool sample)
		{
			_owner = owner;
			_sample = sample;
			_soundRef = ReadString(data, SoundKey);
			_face = new UiState<Face>(sample ? SampleFace(owner, _soundRef) : owner.FaceFor(_soundRef, null, DateTimeOffset.UtcNow));

			var appearance = UiWidgetAppearance.Read(data.ValueKind == JsonValueKind.Object ? data : EmptyObject);
			string background = string.IsNullOrEmpty(appearance.BackgroundColor) ? DefaultBackground : appearance.BackgroundColor;
			string textColor = string.IsNullOrEmpty(appearance.LabelColor) ? DefaultTextColor : appearance.LabelColor;

			_inner = new ViewSession(new UiView(surface, BuildTile(background, textColor)));
			if (!sample)
			{
				owner._client.SoundboardChanged += OnSoundboardChanged;
			}
		}

		public static TileSession Create(SoundWidget owner, UiSurface surface, JsonElement data, bool sample) =>
			new(owner, surface, data, sample);

		private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

		/// <summary>The picker and editor preview: the configured sound's name (or a generic title) with a
		/// running countdown, so the preview shows what a playing tile looks like.</summary>
		private static Face SampleFace(SoundWidget owner, string? soundRef)
		{
			string? name = string.IsNullOrEmpty(soundRef) ? null : owner._client.GetSoundPlayback(soundRef)?.Sound.Name;
			return new Face(name, name is null ? Strings.Widgets.Sound.Sample() : null, true,
				UiProgressReference.Advancing(3_000, DateTimeOffset.UtcNow, 12_000));
		}

		private UiButton BuildTile(string background, string textColor) => new()
		{
			Key = "tile",
			Direction = UiComponentDirections.Vertical,
			Justify = UiComponentJustify.Center,
			Align = UiComponentAlignments.Stretch,
			Padding = 0.07,
			Gap = 0.04,
			Background = background,
			Events =
			[
				UiEventHandler.OnAsync(UiComponentEvents.Press, (_, ct) =>
					_sample ? Task.FromResult(UiEventOutcome.Accepted) : _owner.PlayAsync(_soundRef, ct)),
			],
			Children =
			[
				new UiTextRun
				{
					Key = "title",
					Text = UiText.Optional(() => _face.Value.Name is { } name ? UiText.Of(name) : UiText.Of(_face.Value.Placeholder!.Value)),
					Size = 0.2,
					MinSize = 0.11,
					Wrap = true,
					MaxLines = 3,
					Align = UiComponentAlignments.Center,
					Weight = UiComponentTextWeights.SemiBold,
					Color = textColor,
				},
				new UiWhen
				{
					Key = "countdown",
					Condition = () => _face.Value.Playing && _face.Value.Position is not null,
					Content = () => new UiFragment
					{
						Key = "countdown-parts",
						Children =
						[
							new UiProgressText
							{
								Key = "remaining",
								Value = UiValue.From(() => _face.Value.Position!),
								Format = UiProgressFormats.Remaining,
								Size = 0.2,
								MinSize = 0.12,
								Weight = UiComponentTextWeights.Bold,
								Align = UiComponentAlignments.Center,
							},
							new UiProgressBar
							{
								Key = "progress",
								Value = UiValue.From(() => _face.Value.Position!),
								Thickness = 0.04,
								StartColor = textColor,
								EndColor = textColor,
							},
						],
					},
				},
				// Playing, but the length is not known yet (the sound's first play on a Wave Link that
				// sends no progress): say it plays; the next play counts down.
				new UiWhen
				{
					Key = "playing-unknown",
					Condition = () => _face.Value.Playing && _face.Value.Position is null,
					Content = () => new UiTextRun
					{
						Key = "playing",
						Text = "▶",
						Size = 0.2,
						Align = UiComponentAlignments.Center,
						Color = textColor,
					},
				},
			],
		};

		private void OnSoundboardChanged(SoundboardChange change)
		{
			if (Volatile.Read(ref _disposed) != 0)
			{
				return;
			}

			_face.Value = _owner.FaceFor(_soundRef, _face.Peek().Position, DateTimeOffset.UtcNow);
		}

		public UiTree BuildTree() => _inner.BuildTree();

		public IReadOnlyList<UiPatch> DrainPatches() => _inner.DrainPatches();

		public event EventHandler? Changed
		{
			add => _inner.Changed += value;
			remove => _inner.Changed -= value;
		}

		public event EventHandler<UiSessionFaultedEventArgs>? Faulted
		{
			add => _inner.Faulted += value;
			remove => _inner.Faulted -= value;
		}

		public void Dispatch(UiEvent uiEvent) => _inner.Dispatch(uiEvent);

		public ValueTask DisposeAsync()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0)
			{
				return ValueTask.CompletedTask;
			}

			if (!_sample)
			{
				_owner._client.SoundboardChanged -= OnSoundboardChanged;
			}

			return _inner.DisposeAsync();
		}
	}
}

/// <summary>The adapter between a <see cref="UiView"/> and <see cref="IUiSession"/>, as in Macro Deck's
/// "Serving a view" guide. Disposing the view is what lets a closed session go.</summary>
internal sealed class ViewSession : IUiSession
{
	private readonly UiView _view;

	public ViewSession(UiView view)
	{
		_view = view;
		_view.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
		_view.HandlerFaulted += (_, fault) => Faulted?.Invoke(this, new UiSessionFaultedEventArgs(fault.Exception.Message, fault.Exception));
	}

	public event EventHandler? Changed;

	public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

	public UiTree BuildTree() => _view.Tree;

	public IReadOnlyList<UiPatch> DrainPatches() => _view.DrainPatches();

	public void Dispatch(UiEvent uiEvent) => _view.Dispatch(uiEvent);

	public ValueTask DisposeAsync()
	{
		_view.Dispose();
		return ValueTask.CompletedTask;
	}
}
