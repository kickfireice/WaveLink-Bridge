using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace WaveLinkBridgeUnofficial.Rendering;

/// <summary>What a Soundboard button shows. <c>Remaining</c> null while playing means the length is not
/// measured yet; <c>Progress</c> null hides the bar.</summary>
internal sealed record SoundButtonFace(string Title, bool IsPlaying, TimeSpan? Remaining, double? Progress)
{
	/// <summary>Stable identity of the rendered image: the host refetches bytes only when it changes,
	/// so it covers exactly what is drawn (the bar is quantized to its pixel width).</summary>
	public string Version
	{
		get
		{
			string counter = IsPlaying ? SoundButtonRenderer.FormatRemaining(Remaining) : "";
			int bar = IsPlaying && Progress.HasValue ? SoundButtonRenderer.BarPixels(Progress.Value) : -1;
			string key = string.Join('\u001f', SoundButtonRenderer.TitleLines(Title, IsPlaying).Prepend(counter).Append(bar.ToString(CultureInfo.InvariantCulture)));
			ulong hash = 14695981039346656037UL;
			foreach (char c in key)
			{
				hash = (hash ^ c) * 1099511628211UL;
			}

			return "v1-" + hash.ToString("x16", CultureInfo.InvariantCulture);
		}
	}
}

/// <summary>
/// Draws a Soundboard button as a transparent PNG: the sound's title (wrapped, up to three lines),
/// and while it plays a small remaining-time counter plus a progress bar along the bottom edge. Text is
/// white with a dark outline so it reads on any button colour. PNG because the host does not accept SVG
/// from plugins; a pixel font because the plugin ships no imaging library.
/// </summary>
internal static class SoundButtonRenderer
{
	public const int Size = 144;

	private const int TitleScale = 2;
	private const int CounterScale = 2;
	private const int MaxTitleChars = 11;
	private const int BarMargin = 10;
	private const int BarHeight = 6;
	private const int BarTop = Size - BarMargin - BarHeight;

	private static readonly byte[] White = [255, 255, 255, 255];
	private static readonly byte[] Outline = [0, 0, 0, 200];
	private static readonly byte[] BarTrack = [255, 255, 255, 70];
	private static readonly byte[] Pill = [0, 0, 0, 150];

	public static byte[] Render(SoundButtonFace face)
	{
		var canvas = new byte[Size * Size * 4];
		var lines = TitleLines(face.Title, face.IsPlaying);

		int lineHeight = (PixelFont.Height + 2) * TitleScale;
		int footer = face.IsPlaying ? 44 : 0;
		int blockHeight = (lines.Count * lineHeight) - (2 * TitleScale);
		int top = Math.Max(4, (Size - footer - blockHeight) / 2);
		foreach (string line in lines)
		{
			DrawText(canvas, line, top, TitleScale);
			top += lineHeight;
		}

		if (face.IsPlaying)
		{
			string counter = FormatRemaining(face.Remaining);
			int textWidth = TextWidth(counter, CounterScale);
			int counterTop = BarTop - 8 - (PixelFont.Height * CounterScale);
			FillRect(canvas, ((Size - textWidth) / 2) - 6, counterTop - 5, textWidth + 12, (PixelFont.Height * CounterScale) + 10, Pill);
			DrawText(canvas, counter, counterTop, CounterScale);

			if (face.Progress.HasValue)
			{
				FillRect(canvas, BarMargin, BarTop, Size - (2 * BarMargin), BarHeight, BarTrack);
				FillRect(canvas, BarMargin, BarTop, BarPixels(face.Progress.Value), BarHeight, White);
			}
		}

		return EncodePng(canvas, Size, Size);
	}

	/// <summary>"m:ss" (or "h:mm:ss"), rounded up so the counter reads 0:00 only at the very end;
	/// "-:--" while the length is still being measured.</summary>
	public static string FormatRemaining(TimeSpan? remaining)
	{
		if (remaining is null)
		{
			return "-:--";
		}

		int total = (int)Math.Ceiling(Math.Max(0, remaining.Value.TotalSeconds));
		return total >= 3600
			? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", total / 3600, total / 60 % 60, total % 60)
			: string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", total / 60, total % 60);
	}

	public static int BarPixels(double progress) =>
		(int)Math.Round(Math.Clamp(progress, 0, 1) * (Size - (2 * BarMargin)));

	/// <summary>Word-wrapped title, at most 3 lines (2 while playing, leaving room for the counter),
	/// the last one cut with ".." when the title does not fit.</summary>
	public static IReadOnlyList<string> TitleLines(string title, bool isPlaying)
	{
		int maxLines = isPlaying ? 2 : 3;

		// Words longer than a line are hard-split first, so wrapping only ever deals with pieces that fit.
		var pieces = new List<string>();
		foreach (string word in ToAscii(title).Split(' ', StringSplitOptions.RemoveEmptyEntries))
		{
			for (int i = 0; i < word.Length; i += MaxTitleChars)
			{
				pieces.Add(word.Substring(i, Math.Min(MaxTitleChars, word.Length - i)));
			}
		}

		var lines = new List<string>();
		string current = "";
		int used = 0;
		for (; used < pieces.Count; used++)
		{
			string candidate = current.Length == 0 ? pieces[used] : current + " " + pieces[used];
			if (candidate.Length <= MaxTitleChars)
			{
				current = candidate;
				continue;
			}

			lines.Add(current);
			current = pieces[used];
			if (lines.Count == maxLines)
			{
				break;
			}
		}

		bool truncated = lines.Count == maxLines;
		if (!truncated && current.Length > 0)
		{
			lines.Add(current);
		}

		if (truncated)
		{
			string last = lines[^1];
			lines[^1] = (last.Length > MaxTitleChars - 2 ? last[..(MaxTitleChars - 2)] : last).TrimEnd() + "..";
		}

		return lines.Count > 0 ? lines : ["?"];
	}

	/// <summary>Folds accents (é → e) and drops what the pixel font cannot draw (emoji and the like).</summary>
	private static string ToAscii(string text)
	{
		var builder = new StringBuilder(text.Length);
		foreach (char c in text.Normalize(NormalizationForm.FormD))
		{
			if (c is >= ' ' and <= '~')
			{
				builder.Append(c);
			}
			else if (char.IsWhiteSpace(c))
			{
				builder.Append(' ');
			}
		}

		return builder.ToString();
	}

	private static int TextWidth(string text, int scale) =>
		text.Length == 0 ? 0 : ((text.Length * (PixelFont.Width + 1)) - 1) * scale;

	private static void DrawText(byte[] canvas, string text, int top, int scale)
	{
		int left = (Size - TextWidth(text, scale)) / 2;

		// Outline pass first (every set cell, grown by one scaled pixel), then the white glyphs on top.
		foreach (bool outline in new[] { true, false })
		{
			for (int i = 0; i < text.Length; i++)
			{
				int glyphLeft = left + (i * (PixelFont.Width + 1) * scale);
				for (int y = 0; y < PixelFont.Height; y++)
				{
					for (int x = 0; x < PixelFont.Width; x++)
					{
						if (!PixelFont.IsSet(text[i], x, y))
						{
							continue;
						}

						int px = glyphLeft + (x * scale);
						int py = top + (y * scale);
						if (outline)
						{
							FillRect(canvas, px - 1, py - 1, scale + 2, scale + 2, Outline);
						}
						else
						{
							FillRect(canvas, px, py, scale, scale, White);
						}
					}
				}
			}
		}
	}

	private static void FillRect(byte[] canvas, int left, int top, int width, int height, byte[] rgba)
	{
		for (int y = Math.Max(0, top); y < Math.Min(Size, top + height); y++)
		{
			for (int x = Math.Max(0, left); x < Math.Min(Size, left + width); x++)
			{
				rgba.CopyTo(canvas, ((y * Size) + x) * 4);
			}
		}
	}

	/// <summary>Minimal PNG: 8-bit RGBA, one IDAT, no filtering.</summary>
	internal static byte[] EncodePng(byte[] rgba, int width, int height)
	{
		using var output = new MemoryStream();
		output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

		var header = new byte[13];
		BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
		BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
		header[8] = 8; // bit depth
		header[9] = 6; // RGBA
		WriteChunk(output, "IHDR", header);

		using (var raw = new MemoryStream())
		{
			using (var zlib = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
			{
				for (int y = 0; y < height; y++)
				{
					zlib.WriteByte(0); // filter: none
					zlib.Write(rgba, y * width * 4, width * 4);
				}
			}

			WriteChunk(output, "IDAT", raw.ToArray());
		}

		WriteChunk(output, "IEND", []);
		return output.ToArray();
	}

	private static void WriteChunk(Stream output, string type, byte[] data)
	{
		Span<byte> length = stackalloc byte[4];
		BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
		output.Write(length);

		var typeBytes = Encoding.ASCII.GetBytes(type);
		output.Write(typeBytes);
		output.Write(data);

		uint crc = Crc32(typeBytes, 0xFFFFFFFFu);
		crc = Crc32(data, crc) ^ 0xFFFFFFFFu;
		Span<byte> crcBytes = stackalloc byte[4];
		BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
		output.Write(crcBytes);
	}

	private static readonly uint[] CrcTable = BuildCrcTable();

	private static uint[] BuildCrcTable()
	{
		var table = new uint[256];
		for (uint n = 0; n < 256; n++)
		{
			uint c = n;
			for (int k = 0; k < 8; k++)
			{
				c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
			}

			table[n] = c;
		}

		return table;
	}

	private static uint Crc32(byte[] data, uint crc)
	{
		foreach (byte b in data)
		{
			crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
		}

		return crc;
	}
}
