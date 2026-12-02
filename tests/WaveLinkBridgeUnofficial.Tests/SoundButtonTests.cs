// Expected-output arrays read best inline next to the input they describe.
#pragma warning disable CA1861

using NUnit.Framework;
using WaveLinkBridgeUnofficial.Rendering;
using WaveLinkBridgeUnofficial.WaveLink;

namespace WaveLinkBridgeUnofficial.Tests;

/// <summary>Remaining-time estimate and the drawn button, without Wave Link.</summary>
[TestFixture]
public sealed class SoundButtonTests
{
	private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

	[Test]
	public void The_length_is_measured_from_progress_over_time_and_the_counter_runs_between_updates()
	{
		var estimator = new PlaybackEstimator();
		estimator.Observe("s", true, 0, T0);
		Assert.That(estimator.RemainingSeconds("s", T0), Is.Null, "no length before progress has moved");

		estimator.Observe("s", true, 0.25, T0.AddSeconds(1));

		Assert.That(estimator.KnownLength("s"), Is.EqualTo(4).Within(1e-9));
		Assert.That(estimator.RemainingSeconds("s", T0.AddSeconds(1)), Is.EqualTo(3).Within(1e-9));
		Assert.That(estimator.RemainingSeconds("s", T0.AddSeconds(2.5)), Is.EqualTo(1.5).Within(1e-9));
		Assert.That(estimator.RemainingSeconds("s", T0.AddSeconds(10)), Is.Zero);
	}

	[Test]
	public void A_stopped_sound_has_no_counter_and_its_next_play_counts_down_at_once()
	{
		var estimator = new PlaybackEstimator();
		estimator.Observe("s", true, 0, T0);
		estimator.Observe("s", true, 0.5, T0.AddSeconds(2));
		estimator.Observe("s", false, null, T0.AddSeconds(3));
		Assert.That(estimator.RemainingSeconds("s", T0.AddSeconds(3)), Is.Null);

		estimator.Observe("s", true, 0, T0.AddSeconds(10));

		Assert.That(estimator.RemainingSeconds("s", T0.AddSeconds(10)), Is.EqualTo(4).Within(1e-9));
	}

	[Test]
	public void A_restart_or_loop_starts_a_new_measurement_and_keeps_the_known_length()
	{
		var estimator = new PlaybackEstimator();
		estimator.Observe("s", true, 0, T0);
		estimator.Observe("s", true, 0.9, T0.AddSeconds(9));
		estimator.Observe("s", true, 0.1, T0.AddSeconds(11));

		Assert.That(estimator.RemainingSeconds("s", T0.AddSeconds(11)), Is.EqualTo(9).Within(1e-9));
	}

	[Test]
	public void Jitter_inside_half_a_second_does_not_set_a_length()
	{
		var estimator = new PlaybackEstimator();
		estimator.Observe("s", true, 0, T0);
		estimator.Observe("s", true, 0.2, T0.AddMilliseconds(100));

		Assert.That(estimator.KnownLength("s"), Is.Null);
	}

	[TestCase(null, "-:--")]
	[TestCase(0.0, "0:00")]
	[TestCase(4.2, "0:05")]
	[TestCase(65.0, "1:05")]
	[TestCase(3725.0, "1:02:05")]
	public void The_counter_rounds_up_to_whole_seconds(double? seconds, string expected)
	{
		var remaining = seconds.HasValue ? TimeSpan.FromSeconds(seconds.Value) : (TimeSpan?)null;

		Assert.That(SoundButtonRenderer.FormatRemaining(remaining), Is.EqualTo(expected));
	}

	[Test]
	public void Titles_wrap_on_words_and_truncate_with_dots()
	{
		Assert.That(SoundButtonRenderer.TitleLines("Death sound (Fortnite)", isPlaying: false),
			Is.EqualTo(new[] { "Death sound", "(Fortnite)" }));
		Assert.That(SoundButtonRenderer.TitleLines("Among Us role reveal sound", isPlaying: true),
			Is.EqualTo(new[] { "Among Us", "role reve.." }));
		Assert.That(SoundButtonRenderer.TitleLines("Supercalifragilistic", isPlaying: false),
			Is.EqualTo(new[] { "Supercalifr", "agilistic" }));
		Assert.That(SoundButtonRenderer.TitleLines("go go go go go go go go go", isPlaying: false),
			Is.EqualTo(new[] { "go go go go", "go go go go", "go" }));
	}

	[Test]
	public void Accents_fold_and_undrawable_characters_drop()
	{
		Assert.That(SoundButtonRenderer.TitleLines("Café 🎉", isPlaying: false), Is.EqualTo(new[] { "Cafe" }));
		Assert.That(SoundButtonRenderer.TitleLines("🎉", isPlaying: false), Is.EqualTo(new[] { "?" }));
	}

	[Test]
	public void The_image_is_a_valid_png_of_the_declared_size()
	{
		byte[] png = SoundButtonRenderer.Render(new SoundButtonFace("ENRIQUE!", true, TimeSpan.FromSeconds(7), 0.4));

		Assert.That(png[..8], Is.EqualTo(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
		Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), Is.EqualTo(SoundButtonRenderer.Size));
		Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)), Is.EqualTo(SoundButtonRenderer.Size));

		string? samples = Environment.GetEnvironmentVariable("SOUND_BUTTON_SAMPLES");
		if (!string.IsNullOrEmpty(samples))
		{
			Directory.CreateDirectory(samples);
			File.WriteAllBytes(Path.Combine(samples, "playing.png"), png);
			File.WriteAllBytes(Path.Combine(samples, "idle.png"), SoundButtonRenderer.Render(new SoundButtonFace("Death sound (Fortnite)", false, null, null)));
			File.WriteAllBytes(Path.Combine(samples, "measuring.png"), SoundButtonRenderer.Render(new SoundButtonFace("Among Us role reveal sound", true, null, 0.05)));
			File.WriteAllBytes(Path.Combine(samples, "font.png"), SoundButtonRenderer.Render(new SoundButtonFace(
				"ABCDEFGHIJK LMNOPQRSTUV WXYZ0123456", false, null, null)));
			File.WriteAllBytes(Path.Combine(samples, "font2.png"), SoundButtonRenderer.Render(new SoundButtonFace(
				"abcdefghijk lmnopqrstuv wxyz789!?&", false, null, null)));
		}
	}

	[Test]
	public void The_version_moves_with_what_is_drawn_and_only_then()
	{
		var a = new SoundButtonFace("ENRIQUE!", true, TimeSpan.FromSeconds(7.2), 0.40);
		var sameSecond = a with { Remaining = TimeSpan.FromSeconds(7.9), Progress = 0.401 };
		var nextSecond = a with { Remaining = TimeSpan.FromSeconds(6.5) };

		Assert.That(sameSecond.Version, Is.EqualTo(a.Version));
		Assert.That(nextSecond.Version, Is.Not.EqualTo(a.Version));
		Assert.That((a with { IsPlaying = false }).Version, Is.Not.EqualTo(a.Version));
	}
}
