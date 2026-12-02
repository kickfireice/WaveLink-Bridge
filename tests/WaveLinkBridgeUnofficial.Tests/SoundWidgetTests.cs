using System.Text.Json;
using System.Text.Json.Nodes;
using MacroDeck.Sdk.Ui;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Model.Events;
using MacroDeck.Ui.Model.Nodes;
using MacroDeck.Ui.Model.Surfaces;
using NUnit.Framework;
using Serilog;
using WaveLinkBridgeUnofficial.WaveLink;
using WaveLinkBridgeUnofficial.Widgets;

namespace WaveLinkBridgeUnofficial.Tests;

/// <summary>The "Soundboard sound" widget type against <see cref="FakeWaveLink"/>: the tile it draws,
/// what a press sends, the countdown, and the configuration editor.</summary>
[TestFixture]
[NonParallelizable]
public sealed class SoundWidgetTests
{
	private const string TypeId = "com.kickfireice.wavelink-bridge::sound";
	private const string Enrique = "435bbcd9-7b87-445f-9505-82c7265d87de";

	private static readonly ILogger _logger = Serilog.Core.Logger.None;

	[Test]
	public void The_type_is_configurable_and_starts_on_a_6b6b6b_face()
	{
		var descriptor = SoundWidget.Descriptor();
		using var defaults = JsonDocument.Parse(descriptor.DefaultData!);

		Assert.That(descriptor.Id, Is.EqualTo("sound"));
		Assert.That(descriptor.HasConfiguration, Is.True);
		Assert.That(descriptor.DataSchema, Is.Not.Null.And.Not.Empty);
		Assert.That(defaults.RootElement.GetProperty("backgroundColor").GetString(), Is.EqualTo("#6b6b6b"));
	}

	[Test]
	public async Task A_tile_shows_the_sound_name_on_its_background_and_a_press_plays_it()
	{
		await using var wave = new FakeWaveLink();
		await using var integration = await StartedIntegrationAsync();

		await using var session = await OpenTileAsync(integration, $$"""{"sound":"{{Enrique}}","backgroundColor":"#6b6b6b"}""");
		var root = session.BuildTree().Root;

		Assert.That(root.Type, Is.EqualTo("ui.button"));
		Assert.That(root.Properties["background"].GetString(), Is.EqualTo("#6b6b6b"));
		Assert.That(Texts(root), Does.Contain("ENRIQUE!"));

		session.Dispatch(new UiEvent { NodeId = root.Id, Name = UiComponentEvents.Press });

		await WaitForAsync(() => wave.ParamsOf("triggerSound").Any());
		Assert.That(wave.ParamsOf("triggerSound").Select(p => p!.ToJsonString()),
			Is.EqualTo(new[] { $$"""{"id":"{{Enrique}}"}""" }));
	}

	[Test]
	public async Task A_tile_without_a_stored_colour_still_uses_6b6b6b()
	{
		await using var wave = new FakeWaveLink();
		await using var integration = await StartedIntegrationAsync();

		await using var session = await OpenTileAsync(integration, $$"""{"sound":"{{Enrique}}"}""");

		Assert.That(session.BuildTree().Root.Properties["background"].GetString(), Is.EqualTo("#6b6b6b"));
	}

	[Test]
	public async Task While_the_sound_plays_the_tile_carries_a_running_countdown()
	{
		await using var wave = new FakeWaveLink();
		await using var integration = await StartedIntegrationAsync();
		await using var session = await OpenTileAsync(integration, $$"""{"sound":"{{Enrique}}"}""");
		Assert.That(Find(session.BuildTree().Root, "macrodeck.progress-text"), Is.Null, "no countdown while stopped");

		await wave.NotifyAsync("soundChanged", JsonNode.Parse($$"""{ "id": "{{Enrique}}", "isPlaying": true, "progress": 0.0 }""")!);
		await Task.Delay(600);
		await wave.NotifyAsync("soundChanged", JsonNode.Parse($$"""{ "id": "{{Enrique}}", "progress": 0.2 }""")!);

		UiNode? countdown = null;
		await WaitForAsync(() => (countdown = Find(session.BuildTree().Root, "macrodeck.progress-text")) is not null);
		Assert.That(countdown!.Properties["format"].GetString(), Is.EqualTo("remaining"));
		var progress = countdown.Properties["value"].GetProperty("$progress");
		Assert.That(progress.GetProperty("durationMs").GetInt64(), Is.InRange(2_000, 5_000), "0.2 in ~0.6 s is a ~3 s sound");

		await wave.NotifyAsync("soundChanged", JsonNode.Parse($$"""{ "id": "{{Enrique}}", "isPlaying": false }""")!);
		await WaitForAsync(() => Find(session.BuildTree().Root, "macrodeck.progress-text") is null);
	}

	[Test]
	public async Task The_editor_offers_wave_links_sounds_and_keeps_the_stored_choice()
	{
		await using var wave = new FakeWaveLink();
		await using var integration = await StartedIntegrationAsync();

		var surface = new UiSurface
		{
			Kind = UiSurfaceKinds.Config,
			SessionMode = UiSessionModes.Exclusive,
			Attributes = new Dictionary<string, JsonElement>
			{
				[UiConfigSurfaceAttributes.EntryPoint] = Json("\"widget-config\""),
				[UiConfigSurfaceAttributes.WidgetType] = Json($"\"{TypeId}\""),
				[UiConfigSurfaceAttributes.WidgetData] = Json($$"""{"sound":"{{Enrique}}"}"""),
			},
		};

		var session = await integration.CreateSessionAsync(new UiSessionRequest { UiModelVersion = 1, Surface = surface }, CancellationToken.None);
		Assert.That(session, Is.Not.Null);
		await using var _ = session!;

		var input = Find(session.BuildTree().Root, "choice");
		Assert.That(input, Is.Not.Null);
		string json = JsonSerializer.Serialize(input!.Properties);
		Assert.That(json, Does.Contain("Death sound").And.Contain("ENRIQUE!"));
		Assert.That(json, Does.Contain(Enrique));
	}

	[Test]
	public async Task Another_plugins_widget_type_is_declined()
	{
		await using var integration = new PluginIntegration(_logger);
		var surface = TileSurface("com.example.other::sound", "{}");

		var session = await integration.CreateSessionAsync(new UiSessionRequest { UiModelVersion = 1, Surface = surface }, CancellationToken.None);

		Assert.That(session, Is.Null);
	}

	[Test]
	public void Without_progress_the_length_is_learned_from_a_full_play()
	{
		var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
		var estimator = new PlaybackEstimator();
		estimator.Observe("s", true, null, t0);
		Assert.That(estimator.RemainingSeconds("s", t0.AddSeconds(1)), Is.Null);
		estimator.Observe("s", false, null, t0.AddSeconds(2));

		estimator.Observe("s", true, null, t0.AddSeconds(10));
		Assert.That(estimator.RemainingSeconds("s", t0.AddSeconds(10.5)), Is.EqualTo(1.5).Within(1e-9));

		// Stopped early: shorter than the sound, so the longer play is kept.
		estimator.Observe("s", false, null, t0.AddSeconds(11));
		Assert.That(estimator.KnownLength("s"), Is.EqualTo(2).Within(1e-9));
	}

	private static async Task<PluginIntegration> StartedIntegrationAsync()
	{
		var integration = new PluginIntegration(_logger);
		await integration.InitializeAsync(null!);
		await WaitForAsync(() => integration.GetProfiles().Count == 1);
		return integration;
	}

	private static async Task<IUiSession> OpenTileAsync(PluginIntegration integration, string data)
	{
		var session = await integration.CreateSessionAsync(new UiSessionRequest { UiModelVersion = 1, Surface = TileSurface(TypeId, data) }, CancellationToken.None);
		Assert.That(session, Is.Not.Null);
		return session!;
	}

	private static UiSurface TileSurface(string type, string data) => new()
	{
		Kind = UiSurfaceKinds.Widget,
		SessionMode = UiSessionModes.Shared,
		Attributes = new Dictionary<string, JsonElement>
		{
			[UiWidgetSurfaceAttributes.WidgetId] = Json("\"w1\""),
			[UiWidgetSurfaceAttributes.WidgetType] = Json($"\"{type}\""),
			[UiWidgetSurfaceAttributes.Data] = Json(data),
		},
	};

	private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

	private static UiNode? Find(UiNode node, string type) =>
		node.Type == type ? node : node.Children?.Select(c => Find(c, type)).FirstOrDefault(n => n is not null);

	private static List<string> Texts(UiNode node)
	{
		var texts = new List<string>();
		Collect(node);
		return texts;

		void Collect(UiNode n)
		{
			if (n.Properties is { } p && p.TryGetValue("text", out var text))
			{
				texts.Add(text.ValueKind == JsonValueKind.String ? text.GetString()! : text.GetRawText());
			}

			foreach (var child in n.Children ?? [])
			{
				Collect(child);
			}
		}
	}

	private static async Task WaitForAsync(Func<bool> condition)
	{
		var deadline = DateTime.UtcNow.AddSeconds(15);
		while (!condition())
		{
			if (DateTime.UtcNow > deadline)
			{
				Assert.Fail("Timed out waiting for the fake Wave Link.");
			}

			await Task.Delay(50);
		}
	}
}
