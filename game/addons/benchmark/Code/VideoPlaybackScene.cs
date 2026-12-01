using System;

/// <summary>
/// Benchmark scene for concurrent video playback.
/// Manages 4 VideoCell panels (2x2 grid) via VideoPlaybackPanel.
/// </summary>
public sealed class VideoPlaybackScene : Component, IBenchmarkComponent
{
	public sealed class VideoEntry
	{
		[Property] public string Url { get; set; } = "";
		[Property] public string Title { get; set; } = "";
		[Property] public string Codec { get; set; } = "";
		[Property] public bool Muted { get; set; }
	}

	[Property] public string TestName { get; set; } = "video.playback";
	[Property] public float Duration { get; set; } = 15f;

	[Property, InlineEditor]
	public VideoEntry[] Videos { get; set; }

	string IBenchmarkComponent.Name => TestName;

	float IBenchmarkComponent.Duration => Duration;

	void IBenchmarkComponent.End() { }
}
