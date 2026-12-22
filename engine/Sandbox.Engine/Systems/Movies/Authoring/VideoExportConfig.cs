using System.IO;
using System.Text.Json.Serialization;
using Sandbox.Rendering;

namespace Sandbox.MovieMaker;

/// <summary>
/// Controls how many sub-frames are rendered for every final exported frame. Higher will make motion
/// smoother, but at the expense of taking longer to render. Values are in Hz.
/// </summary>
[Expose]
public enum MotionQuality
{
	Low = 4,
	Medium = 16,
	High = 64
}

/// <summary>
/// Describes how long the sensor is exposed for each output frame. Between 0 and 360, with 360
/// being exposed for the entire frame.
/// </summary>
[Expose]
public enum Exposure
{
	Instant = 0,
	VeryFast = 30,
	Fast = 90,
	Medium = 180,
	Slow = 270,
	VerySlow = 360
}

[Expose]
public enum ExportMode
{
	/// <summary>
	/// Write a single .mp4 or .webm video file.
	/// </summary>
	[Icon( "video_file" )]
	VideoFile,

	/// <summary>
	/// Write separate .png or .jpg image files for each frame.
	/// </summary>
	[Icon( "auto_awesome_motion" )]
	ImageSequence,

	/// <summary>
	/// Write a single .png or .jpg image file containing a grid of frames.
	/// </summary>
	[Icon( "grid_view" )]
	ImageAtlas
}

[Expose]
public sealed class VideoExportConfig
{
	/// <summary>
	/// Output frame rate of the final video.
	/// </summary>
	[Feature( "Dimensions", Icon = "aspect_ratio" )]
	public int FrameRate { get; set; } = 60;

	/// <summary>
	/// Output resolution of the final video.
	/// </summary>
	[Feature( "Dimensions", Icon = "aspect_ratio" )]
	public Vector2Int Resolution { get; set; } = new( 1920, 1080 );

	/// <summary>
	/// MSAA level to use when rendering.
	/// </summary>
	[Feature( "Dimensions", Icon = "grain" )]
	public MultisampleAmount MultisampleAmount { get; set; } = MultisampleAmount.Multisample2x;

	/// <summary>
	/// How many frames to render and discard before exporting, to warm up any temporal ray traced elements.
	/// </summary>
	[JsonIgnore, Hide]
	public int WarmupFrameCount { get; set; } = 256;

	[Feature( "Encoding", Icon = "terminal" )]
	public ExportMode Mode { get; set; }

	[Feature( "Encoding", Icon = "terminal" ), JsonIgnore, ShowIf( nameof( Mode ), ExportMode.VideoFile )]
	public bool UseRecommendedBitrate
	{
		get => CustomBitrate <= 0;
		set => CustomBitrate = value ? 0 : RecommendedBitrate;
	}

	private bool ShowCustomBitrate => Mode == ExportMode.VideoFile && !UseRecommendedBitrate;
	private bool ShowRecommendedBitrate => Mode == ExportMode.VideoFile && UseRecommendedBitrate;

	/// <summary>
	/// How many Mbit/s to attempt to export at. If this value is too low, some frames may get skipped for some reason.
	/// </summary>
	[Feature( "Encoding", Icon = "terminal" ), Title( "Bitrate (Mbit/s)" )]
	[ShowIf( nameof( ShowCustomBitrate ), true )]
	[Range( 1, VideoWriter.MaxBitrate )]
	public int CustomBitrate { get; set; }

	/// <summary>
	/// Bitrate the video is written at, in Mbit/s.
	/// </summary>
	[JsonIgnore]
	public int Bitrate => Math.Min( UseRecommendedBitrate ? RecommendedBitrate : CustomBitrate, VideoWriter.MaxBitrate );

	private const float RecommendedBitsPerPixel = 0.2f;

	/// <inheritdoc cref="CustomBitrate"/>
	[Feature( "Encoding", Icon = "terminal" ), Title( "Bitrate (Mbit/s)" ), JsonIgnore]
	[ShowIf( nameof( ShowRecommendedBitrate ), true )]
	public int RecommendedBitrate => Math.Clamp( (int)MathF.Ceiling( (float)Resolution.x * Resolution.y * FrameRate * RecommendedBitsPerPixel / 1_000_000 ), 1, VideoWriter.MaxBitrate );

	/// <summary>
	/// The video codec. H.264 plays almost everywhere, but only goes in MP4, so a WebM export
	/// uses AV1 instead.
	/// </summary>
	[Feature( "Encoding", Icon = "terminal" ), ShowIf( nameof( Mode ), ExportMode.VideoFile )]
	public VideoWriter.Codec Codec { get; set; } = VideoWriter.Codec.H264;

	[Feature( "Encoding", Icon = "terminal" ), ShowIf( nameof( Mode ), ExportMode.VideoFile )]
	public VideoWriter.EncodingPreset Preset { get; set; } = VideoWriter.EncodingPreset.Quality;

	/// <summary>
	/// Record the game's sound into the video. While exporting, the game runs on the export's clock and the speakers
	/// go quiet.
	/// </summary>
	[Feature( "Encoding", Icon = "terminal" ), ShowIf( nameof( Mode ), ExportMode.VideoFile )]
	public bool IncludeAudio { get; set; }

	/// <summary>
	/// The audio codec. AAC plays almost everywhere, but only goes in MP4, so a WebM export
	/// uses Opus instead.
	/// </summary>
	[Feature( "Encoding", Icon = "terminal" ), ShowIf( nameof( Mode ), ExportMode.VideoFile )]
	public VideoWriter.AudioCodec AudioCodec { get; set; } = VideoWriter.AudioCodec.AAC;

	/// <summary>
	/// Describes how long the sensor is exposed for each output frame.
	/// </summary>
	[Feature( "Motion", Icon = "animation" )]
	public Exposure Exposure { get; set; } = Exposure.Medium;

	/// <summary>
	/// Controls how many sub-frames are rendered for every final exported frame. Higher will make motion
	/// smoother, but at the expense of taking longer to render.
	/// </summary>
	[HideIf( nameof( Exposure ), Exposure.Instant )]
	[Feature( "Motion", Icon = "animation" )]
	public MotionQuality MotionQuality { get; set; } = MotionQuality.Medium;

	[JsonIgnore, Hide]
	public int SubFramesPerFrame => Exposure == Exposure.Instant ? 1 : Math.Max( 1, (int)MotionQuality );

	/// <summary>
	/// The settings for a <see cref="VideoWriter"/> writing this export to <paramref name="filePath"/>,
	/// whose extension picks the container.
	/// </summary>
	public VideoWriter.Config GetVideoWriterConfig( string filePath )
	{
		var container = GetContainerForExtension( Path.GetExtension( filePath ) );

		// WebM can't hold H.264 or AAC, so a .webm file gets AV1 and Opus in their place
		var webm = container == VideoWriter.Container.WebM;

		return new()
		{
			FrameRate = FrameRate,
			Width = Resolution.x,
			Height = Resolution.y,
			Bitrate = Bitrate,
			Codec = webm && Codec == VideoWriter.Codec.H264 ? VideoWriter.Codec.AV1 : Codec,
			Container = container,
			Preset = Preset,
			AudioCodec = webm ? VideoWriter.AudioCodec.Opus : AudioCodec,
			GameAudio = IncludeAudio,
			TicksPerFrame = SubFramesPerFrame
		};
	}

	private static VideoWriter.Container GetContainerForExtension( string extension )
	{
		return extension.ToLowerInvariant() switch
		{
			".mp4" => VideoWriter.Container.MP4,
			".webm" => VideoWriter.Container.WebM,
			".webp" => VideoWriter.Container.WebP,
			_ => VideoWriter.Container.MP4
		};
	}
}
