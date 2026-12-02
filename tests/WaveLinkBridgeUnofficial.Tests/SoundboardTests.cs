// Expected-payload arrays read best inline next to the call they describe; each runs once per test.
#pragma warning disable CA1861

using System.Text.Json;
using System.Text.Json.Nodes;
using MacroDeck.Plugin.Hosting.Integrations.HostApis;
using MacroDeck.Plugin.Protocol.Capabilities.Actions;
using MacroDeck.Plugin.Testing;
using MacroDeck.Sdk.Profiles;
using NUnit.Framework;
using Serilog;
using WaveLinkBridgeUnofficial.WaveLink;

namespace WaveLinkBridgeUnofficial.Tests;

/// <summary>
/// Soundboard against <see cref="FakeWaveLink"/>: asserts the JSON-RPC payloads the plugin sends
/// (the ones Elgato's Stream Deck plugin sends) and the virtual profile built from the sounds.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class SoundboardTests
{
	private static readonly ILogger _logger = Serilog.Core.Logger.None;

	private static async Task<WaveLinkClient> ConnectedClientAsync()
	{
		var client = new WaveLinkClient(_logger);
		await client.StartAsync();
		await WaitForAsync(() => client.IsConnected && client.ReadSoundboard().Supported.HasValue);
		return client;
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

	[Test]
	public async Task Sounds_and_categories_load_on_connect()
	{
		await using var wave = new FakeWaveLink();
		await using var client = await ConnectedClientAsync();

		var board = client.ReadSoundboard();
		Assert.That(board.Supported, Is.True);
		Assert.That(board.CategoriesSupported, Is.True);
		Assert.That(board.Sounds.Select(s => s.Name), Is.EqualTo(new[] { "Death sound", "ENRIQUE!" }));
		Assert.That(board.Sounds[0].CategoryId, Is.Null);
		Assert.That(board.Sounds[1].CategoryId, Is.EqualTo("cat-1"));
		Assert.That(board.Categories.Single().Name, Is.EqualTo("Memes"));
	}

	[Test]
	public async Task Playing_a_sound_sends_triggerSound_with_its_id_by_id_or_by_name()
	{
		await using var wave = new FakeWaveLink();
		await using var client = await ConnectedClientAsync();

		await client.TriggerSoundAsync("35162c39-ccf4-470b-8898-8a31f6f141fc", CancellationToken.None);
		await client.TriggerSoundAsync("enrique!", CancellationToken.None);

		var sent = wave.ParamsOf("triggerSound").Select(p => p!.ToJsonString()).ToList();
		Assert.That(sent, Is.EqualTo(new[]
		{
			"""{"id":"35162c39-ccf4-470b-8898-8a31f6f141fc"}""",
			"""{"id":"435bbcd9-7b87-445f-9505-82c7265d87de"}""",
		}));
	}

	[Test]
	public async Task An_unknown_sound_is_not_found_and_nothing_is_triggered()
	{
		await using var wave = new FakeWaveLink();
		await using var client = await ConnectedClientAsync();

		var ex = Assert.ThrowsAsync<WaveLinkNotFoundException>(() => client.TriggerSoundAsync("nope", CancellationToken.None));
		Assert.That(ex!.Kind, Is.EqualTo("sound"));
		Assert.That(wave.ParamsOf("triggerSound"), Is.Empty);
	}

	[Test]
	public async Task Shuffle_sends_the_scope_and_returns_the_picked_sound()
	{
		await using var wave = new FakeWaveLink();
		await using var client = await ConnectedClientAsync();

		string? picked = await client.TriggerRandomSoundAsync(WaveLinkClient.AllSoundsCategory, CancellationToken.None);
		await client.TriggerRandomSoundAsync(WaveLinkClient.UncategorizedCategory, CancellationToken.None);
		await client.TriggerRandomSoundAsync("Memes", CancellationToken.None);

		Assert.That(picked, Is.EqualTo(wave.RandomSoundId));
		var sent = wave.ParamsOf("triggerRandomSound").Select(p => p!.ToJsonString()).ToList();
		Assert.That(sent, Is.EqualTo(new[]
		{
			"""{"scope":"all"}""",
			"""{"scope":"uncategorized"}""",
			"""{"scope":"category","categoryId":"cat-1"}""",
		}));
	}

	[Test]
	public async Task Notifications_update_the_cache_and_flag_layout_changes_only_when_the_list_changes()
	{
		await using var wave = new FakeWaveLink();
		await using var client = await ConnectedClientAsync();
		var raised = new List<SoundboardChange>();
		client.SoundboardChanged += change =>
		{
			lock (raised)
			{
				raised.Add(change);
			}
		};

		await wave.NotifyAsync("soundChanged", JsonNode.Parse("""{ "id": "35162c39-ccf4-470b-8898-8a31f6f141fc", "isPlaying": true }""")!);
		await WaitForAsync(() => client.TryGetSoundPlaying("35162c39-ccf4-470b-8898-8a31f6f141fc") == true);

		await wave.NotifyAsync("soundsChanged", JsonNode.Parse("""{ "sounds": [ { "id": "new-sound", "friendlyName": "Airhorn", "isPlaying": false } ] }""")!);
		await WaitForAsync(() => client.ReadSoundboard().Sounds.Count == 1);

		Assert.That(client.ReadSoundboard().Sounds.Single().Name, Is.EqualTo("Airhorn"));
		lock (raised)
		{
			// Started playing (no layout change), then a new list (layout) that also drops the playing sound.
			Assert.That(raised, Is.EqualTo(new[] { new SoundboardChange(false, true), new SoundboardChange(true, true) }));
		}
	}

	[Test]
	public async Task A_wave_link_without_the_soundboard_reports_unsupported_and_stays_connected()
	{
		await using var wave = new FakeWaveLink { Sounds = null, Categories = null };
		await using var client = await ConnectedClientAsync();

		Assert.That(client.IsConnected, Is.True);
		Assert.That(client.ReadSoundboard().Supported, Is.False);
		var ex = Assert.ThrowsAsync<WaveLinkNotFoundException>(() => client.TriggerSoundAsync("anything", CancellationToken.None));
		Assert.That(ex!.Kind, Is.EqualTo("soundboard"));
	}

	[Test]
	public async Task Sounds_without_categories_still_play()
	{
		await using var wave = new FakeWaveLink { Categories = null };
		await using var client = await ConnectedClientAsync();

		Assert.That(client.ReadSoundboard().Supported, Is.True);
		Assert.That(client.ReadSoundboard().CategoriesSupported, Is.False);
		await client.TriggerSoundAsync("Death sound", CancellationToken.None);
		Assert.That(wave.ParamsOf("triggerSound"), Has.Exactly(1).Items);
	}

	[Test]
	public async Task The_soundboard_profile_has_one_button_per_sound_and_a_press_plays_it()
	{
		await using var wave = new FakeWaveLink();
		var notifier = new RecordingNotifier();
		await using var integration = new PluginIntegration(_logger, notifier);
		await integration.InitializeAsync(null!);
		await WaitForAsync(() => integration.GetProfiles().Count == 1);

		var profile = integration.GetProfiles().Single();
		var folder = profile.Folders.Single();
		Assert.That(profile.Id, Is.EqualTo(PluginIntegration.SoundboardProfileId));
		Assert.That(folder.Widgets, Has.Count.EqualTo(2));
		Assert.That(folder.Widgets.All(w => w.Type == "ActionButton"), Is.True);
		Assert.That(folder.Widgets.Select(w => (w.PositionX, w.PositionY)), Is.EqualTo(new[] { (0, 0), (1, 0) }));
		Assert.That(folder.Widgets.Select(w => JsonDocument.Parse(w.Data!).RootElement.GetProperty("label").GetString()),
			Is.EqualTo(new[] { "Death sound", "ENRIQUE!" }));
		Assert.That(profile.Folders.SelectMany(f => f.Widgets).All(w => !w.Id.Contains("::", StringComparison.Ordinal)), Is.True);
		Assert.That(notifier.Kinds, Does.Contain("virtual-profiles"));

		var second = folder.Widgets[1];
		await integration.HandleWidgetInteractionAsync(profile.Id, folder.Id, second.Id, new WidgetInteraction("onShortPress"));
		await integration.HandleWidgetInteractionAsync(profile.Id, folder.Id, second.Id, new WidgetInteraction("onLongPress"));

		Assert.That(wave.ParamsOf("triggerSound").Select(p => p!.ToJsonString()),
			Is.EqualTo(new[] { """{"id":"435bbcd9-7b87-445f-9505-82c7265d87de"}""" }));
	}

	[Test]
	public async Task The_play_sound_action_plays_through_the_harness()
	{
		await using var wave = new FakeWaveLink();
		await using var harness = PluginTestHarness.Create(builder => builder
			.UseLocalization(Strings.LocalizationCatalog)
			.RegisterIntegration<PluginIntegration>());
		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync("play-sound", new Dictionary<string, object?>
		{
			["soundMode"] = "play",
			["sound"] = "35162c39-ccf4-470b-8898-8a31f6f141fc",
		});

		Assert.That(outcome.Succeeded, Is.True);
		await WaitForAsync(() => wave.ParamsOf("triggerSound").Any());
	}

	[Test]
	public async Task A_playing_button_shows_its_title_and_a_counter_once_progress_has_moved()
	{
		await using var wave = new FakeWaveLink();
		await using var harness = PluginTestHarness.Create(builder => builder
			.UseLocalization(Strings.LocalizationCatalog)
			.RegisterIntegration<PluginIntegration>());
		await harness.InitializeIntegrationsAsync();
		var parameters = new Dictionary<string, object?> { ["soundMode"] = "play", ["sound"] = "35162c39-ccf4-470b-8898-8a31f6f141fc" };

		ActionIconResult? idle = null;
		await WaitForAsync(() =>
		{
			idle = harness.Actions.GetActionIconAsync("play-sound", parameters).GetAwaiter().GetResult().DataAs<ActionIconResult>();
			return idle is { HasValue: true };
		});

		Assert.That(idle!.MediaType, Is.EqualTo("image/png"));
		// The harness has no host to upload icon bytes to, so a served image surfaces as the upload
		// failing; a version the plugin had no image for would answer HasValue = false instead.
		var contentOutcome = await harness.Actions.GetActionIconContentAsync("play-sound", idle.Version, parameters);
		Assert.That(contentOutcome.Succeeded
			? contentOutcome.DataAs<ActionIconContentResult>()!.HasValue
			: contentOutcome.Error!.Message.Contains("Uploading the icon", StringComparison.Ordinal), Is.True);

		// Start playing and report progress twice, 600 ms apart: the rate gives a length, so the
		// counter appears and the image version moves.
		const string Sound = "35162c39-ccf4-470b-8898-8a31f6f141fc";
		await wave.NotifyAsync("soundChanged", JsonNode.Parse($$"""{ "id": "{{Sound}}", "isPlaying": true, "progress": 0.0 }""")!);
		await Task.Delay(600);
		await wave.NotifyAsync("soundChanged", JsonNode.Parse($$"""{ "id": "{{Sound}}", "progress": 0.2 }""")!);

		ActionIconResult? playing = null;
		await WaitForAsync(() =>
		{
			playing = harness.Actions.GetActionIconAsync("play-sound", parameters).GetAwaiter().GetResult().DataAs<ActionIconResult>();
			return playing is { HasValue: true } && playing.Version != idle.Version;
		});

		Assert.That(playing!.Version, Is.Not.EqualTo(idle.Version));
	}

	[Test]
	public async Task No_icon_is_claimed_for_a_sound_wave_link_does_not_have()
	{
		await using var wave = new FakeWaveLink();
		await using var harness = PluginTestHarness.Create(builder => builder
			.UseLocalization(Strings.LocalizationCatalog)
			.RegisterIntegration<PluginIntegration>());
		await harness.InitializeIntegrationsAsync();
		await WaitForAsync(() => harness.Actions.GetActionIconAsync("play-sound",
			new Dictionary<string, object?> { ["sound"] = "Death sound" }).GetAwaiter().GetResult().DataAs<ActionIconResult>() is { HasValue: true });

		var missing = (await harness.Actions.GetActionIconAsync("play-sound",
			new Dictionary<string, object?> { ["sound"] = "not-a-sound" })).DataAs<ActionIconResult>();

		Assert.That(missing is null || !missing.HasValue, Is.True);
	}

	[Test]
	public async Task No_profile_is_offered_before_wave_link_confirms_a_soundboard()
	{
		await using var integration = new PluginIntegration(_logger);

		Assert.That(integration.GetProfiles(), Is.Empty);
	}

	private sealed class RecordingNotifier : IPluginCatalogNotifier
	{
		private readonly List<string> _kinds = [];

		public IReadOnlyList<string> Kinds
		{
			get
			{
				lock (_kinds)
				{
					return [.. _kinds];
				}
			}
		}

		public void CatalogChanged(string kind, string? localId = null, string? reason = null)
		{
			lock (_kinds)
			{
				_kinds.Add(kind);
			}
		}
	}
}
