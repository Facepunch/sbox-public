using Borealis.Backend.Upscalers;
using GpuViewConstants = Borealis.Gpu.ViewConstants;

namespace Sandbox;

/// <summary>
/// Upscales scene colour and depth to display resolution before post processing. FSR3 and DLSS use jitter and motion
/// vectors.
/// </summary>
internal sealed class BorealisVulkanUpscaler : IDisposable
{
	/// <summary>Native's <c>EUpscalerMode</c>.</summary>
	internal enum Mode { Off = 0, Stretch = 1, Fsr1 = 2, Fsr3 = 3, Dlss = 4 }

	static readonly StringToken FsrInput = "FsrInput";
	static readonly StringToken FsrOutput = "FsrOutput";
	static readonly StringToken FsrInputViewportSize = "FsrInputViewportSize";
	static readonly StringToken FsrInputSize = "FsrInputSize";
	static readonly StringToken FsrOutputSize = "FsrOutputSize";
	static readonly StringToken FsrRcasAttenuation = "FsrRcasAttenuation";
	static readonly StringToken SourceDepth = "SourceDepth";

	// FSR1 works in 16x16 tiles, 64 threads each
	const int Fsr1TileSize = 16;

	/// <summary>
	/// Chooses the upscaling mode and render scale from the player settings. A sub-native scale without an upscaler uses a
	/// bilinear stretch.
	/// </summary>
	internal static (Mode Mode, float Scale) Settings()
	{
		// Read again only when a convar changed, here or in native: the convars come from native as new strings each time
		var changes = ConVarSystem.Changes;
		if ( settingsRead && settingsChanges == changes ) return settings;
		(settingsRead, settingsChanges) = (true, changes);
		return settings = ReadSettings();
	}

	static bool settingsRead;
	static int settingsChanges;
	static (Mode Mode, float Scale) settings;
	static float settingsSharpness;
	static DlssChoice settingsDlss;

	/// <summary>
	/// DLSS as the settings ask for it: NVIDIA's quality mode, or a render scale of the player's own (<c>r_dlss_scale</c>;
	/// 0 for none, the mode is then the library's choice), and the render preset.
	/// </summary>
	internal readonly record struct DlssChoice( DlssMode Mode, float CustomScale, int Preset );

	/// <summary>The engine's DLSS quality (<c>r_dlss_quality</c>, native's order) as NVIDIA's quality mode.</summary>
	internal static DlssMode DlssModeOf( int quality ) => quality switch
	{
		0 => DlssMode.UltraPerformance,
		1 => DlssMode.Performance,
		2 => DlssMode.Balanced,
		3 => DlssMode.Quality,
		4 => DlssMode.Dlaa,
		_ => DlssMode.Performance,
	};

	/// <summary>DLSS's settings as last read, for <see cref="Mode.Dlss"/>.</summary>
	internal static DlssChoice DlssSettingsChoice
	{
		get
		{
			Settings();
			return settingsDlss;
		}
	}

	static (Mode Mode, float Scale) ReadSettings()
	{
		var mode = (Mode)Math.Clamp( ConVarSystem.GetInt( "r_upscaling", 0, true ), 0, (int)Mode.Dlss );
		if ( mode == Mode.Stretch ) mode = Mode.Off;

		var dlssQuality = ConVarSystem.GetInt( "r_dlss_quality", 1, true );
		var dlssScale = DlssSettings.ScalePercent > 0 ? Math.Clamp( DlssSettings.ScalePercent / 100.0f, DlssSettings.MinScale, 1.0f ) : 0;
		settingsDlss = new DlssChoice( dlssScale > 0 ? DlssMode.Auto : DlssModeOf( dlssQuality ), dlssScale, Math.Clamp( DlssSettings.Preset, 0, 15 ) );

		var scale = mode switch
		{
			Mode.Fsr3 => QualityScale( ConVarSystem.GetInt( "r_fsr3_quality", 1, true ) ),
			Mode.Dlss => dlssScale > 0 ? dlssScale : QualityScale( dlssQuality ),
			_ => Math.Clamp( ConVarSystem.GetFloat( "r_render_scale", 1.0f, true ), 0.4f, 1.0f ),
		};

		settingsSharpness = mode switch
		{
			Mode.Fsr1 => Math.Clamp( ConVarSystem.GetFloat( "r_fsr_rcas_sharpness", 0.25f, true ), 0.0f, 1.0f ),
			Mode.Fsr3 => Math.Clamp( ConVarSystem.GetFloat( "r_fsr3_sharpness", 0.5f, true ), 0.0f, 1.0f ),
			Mode.Dlss => Math.Clamp( DlssSettings.Sharpness, 0.0f, 1.0f ),
			_ => 0,
		};

		if ( mode == Mode.Off && scale < 1.0f ) mode = Mode.Stretch;
		return (mode, scale);
	}

	/// <summary>Below native resolution, temporal upscalers sample one mip finer than the display-size mip.</summary>
	internal static float MipBias( float scale ) => scale >= 1.0f || scale <= 0.0f ? 0.0f : MathF.Log2( scale ) - 1.0f;

	/// <summary>A quality preset's render scale, shared by FSR3 and DLSS (native's <c>QualityPresetToScale</c>).</summary>
	internal static float QualityScale( int quality ) => quality switch
	{
		0 => 1.0f / 3.0f,
		1 => 1.0f / 2.0f,
		2 => 1.0f / 1.7f,
		3 => 1.0f / 1.5f,
		4 => 1.0f,
		_ => 1.0f / 2.0f,
	};

	readonly BorealisVulkanRenderBackend backend;

	public BorealisVulkanUpscaler( BorealisVulkanRenderBackend backend ) => this.backend = backend;

	/// <summary>The mode this frame upscales with; <see cref="Mode.Off"/> renders at the display size.</summary>
	public Mode Active { get; private set; }

	/// <summary>The size the scene renders at this frame.</summary>
	public Vector2Int RenderSize { get; private set; }

	/// <summary>The size it's upscaled to.</summary>
	public Vector2Int DisplaySize { get; private set; }

	/// <summary>Whether a temporal upscaler (FSR3, DLSS) runs this frame: the frame is jittered.</summary>
	public bool IsTemporal => temporal is not null && Active is Mode.Fsr3 or Mode.Dlss;

	/// <summary>Whether the scene renders single-sampled: every mode but the stretch, as native turns MSAA off for them.</summary>
	public bool SingleSampled => Active is Mode.Fsr1 or Mode.Fsr3 or Mode.Dlss;

	/// <summary>This frame's jitter in pixels (temporal modes), and as a clip-space offset for the projection.</summary>
	public Vector2 Jitter { get; private set; }
	public Vector2 ClipJitter => RenderSize.x < 1 ? default : new Vector2( 2.0f * Jitter.x / RenderSize.x, -2.0f * Jitter.y / RenderSize.y );

	TemporalUpscaler temporal;
	CutDetector cuts;

	/// <summary>Forget the last frame: the next one cuts, resetting a temporal upscaler's history, as a new view's first does.</summary>
	internal void ForgetHistory() => cuts = default;
	float sharpness;
	int jitterIndex;
	double lastDispatch = -1;
	bool resetHistory;
	static bool warnedDlss, warnedFsr3;

	// The temporal upscaler recorded nothing last frame (the library failed it): it's dropped at the next Begin, and the
	// same settings and sizes aren't tried again, so frames stop being jittered for an upscale that doesn't happen
	bool dispatchFailed;

	// Retry failed upscaler creation only after a size or settings change. Initializing the vendor library can be expensive.
	(TemporalUpscalerKind Kind, Vector2Int Render, Vector2Int Display, DlssOptions Options)? failed;

	// NVIDIA's render size for the last DLSS quality mode and display size asked about
	(DlssMode Mode, Vector2Int Display, Vector2Int Render, bool Found) optimal;
	static bool describedDlss;

	Texture output, intermediate, depth, motionVectors, temporalDepth;
	RenderTarget depthTarget, motionTarget, temporalDepthTarget;
	static Material motionMaterial;
	ComputeShader easu, rcas;
	RenderAttributes easuAttributes, rcasAttributes, depthAttributes;

	/// <summary>
	/// Selects render size and jitter before scene rendering. Without temporal history, FSR3 and DLSS fall back to FSR1
	/// below native resolution and turn off at native resolution.
	/// </summary>
	public bool Begin( Vector2Int display, bool allowed, bool temporalAllowed = true )
	{
		var (mode, scale) = allowed ? Settings() : (Mode.Off, 1.0f);
		sharpness = allowed ? settingsSharpness : 0;
		if ( !temporalAllowed && mode is Mode.Fsr3 or Mode.Dlss )
		{
			mode = scale < 1.0f ? Mode.Fsr1 : Mode.Off;
			sharpness = mode == Mode.Fsr1 ? 0.25f : 0;
		}
		DisplaySize = display;
		var render = new Vector2Int( Math.Max( 1, (int)(scale * display.x) ), Math.Max( 1, (int)(scale * display.y) ) );

		// DLSS: NVIDIA's own render size for the quality mode where the library answers, and the mode and preset it's made with
		var options = DlssOptions.Default;
		if ( mode == Mode.Dlss && TemporalUpscaler.SupportsDlssOptions( backend.Device ) )
		{
			var dlss = settingsDlss;
			options = new DlssOptions( dlss.Mode, dlss.Preset );
			if ( dlss.CustomScale <= 0 && OptimalRenderSize( dlss.Mode, display, out var size ) ) render = size;
		}

		if ( mode is Mode.Fsr3 or Mode.Dlss && !EnsureTemporal( mode, render, display, options ) )
		{
			if ( mode == Mode.Dlss && !warnedDlss )
			{
				warnedDlss = true;
				// An NVIDIA GPU whose DLSS didn't start says why above (Borealis.Vulkan: ...)
				Log.Warning( TemporalUpscaler.Supports( backend.Device, TemporalUpscalerKind.Dlss )
					? "DLSS (r_upscaling 4) couldn't start on this system - falling back to no upscaling."
					: "DLSS (r_upscaling 4) is unavailable on this system (requires an NVIDIA GPU) - falling back to no upscaling." );
			}
			else if ( mode == Mode.Fsr3 && !warnedFsr3 )
			{
				warnedFsr3 = true;
				Log.Warning( "FSR3 (r_upscaling 3) couldn't start on this system - falling back to no upscaling." );
			}

			mode = Mode.Off;
		}

		if ( mode is not (Mode.Fsr3 or Mode.Dlss) ) DropTemporal();

		Active = mode;
		Jitter = default;
		if ( mode == Mode.Off )
		{
			RenderSize = display;
			ReleaseTargets();
			return false;
		}

		RenderSize = render;
		if ( temporal is not null )
		{
			// Native's global mip bias, while a temporal upscaler runs: it lapses once none asks. From the size rendered, which
			// for DLSS can be NVIDIA's rather than the quality mode's scale
			backend.RequestMipBias( MipBias( (float)render.x / display.x ) );

			var (x, y) = temporal.Jitter( jitterIndex );
			jitterIndex = (jitterIndex + 1) % temporal.JitterPhaseCount;
			Jitter = new Vector2( x, y );
		}

		MakeTargets();
		return true;
	}

	/// <summary>Resets temporal history on a camera cut to avoid blending unrelated views.</summary>
	public void Track( Vector3 position, Rotation rotation, object world )
	{
		var cut = cuts.Cut( position, rotation, world, Application.FrameCount );
		if ( cut && IsTemporal ) resetHistory = true;
	}

	/// <summary>
	/// Treats the first render, skipped frames, world changes and abrupt pose changes as cuts.
	/// World and pose checks also apply to repeated renders in the same frame.
	/// </summary>
	internal struct CutDetector
	{
		/// <summary>The most a camera moves in a frame without cutting: 256 inches, about 6.5 metres.</summary>
		public const float TeleportDistance = 256.0f;

		/// <summary>The most a camera turns in a frame without cutting, in degrees.</summary>
		public const float TeleportAngle = 45.0f;

		Vector3 position;
		Rotation rotation;
		object world;
		ulong frame;
		bool seen;

		/// <summary>Whether <paramref name="frame"/>'s pose cuts from the last one seen, which it then becomes.</summary>
		public bool Cut( Vector3 position, Rotation rotation, object world, ulong frame )
		{
			var cut = !seen || frame > this.frame + 1 || !ReferenceEquals( world, this.world )
				|| position.Distance( this.position ) > TeleportDistance || rotation.Distance( this.rotation ) > TeleportAngle;
			(this.position, this.rotation, this.world, this.frame, seen) = (position, rotation, world, frame, true);
			return cut;
		}
	}

	/// <summary>NVIDIA's render size for a DLSS quality mode at this display size, asked once per mode and size.</summary>
	bool OptimalRenderSize( DlssMode mode, Vector2Int display, out Vector2Int render )
	{
		if ( optimal.Mode != mode || optimal.Display != display )
		{
			var found = TemporalUpscaler.TryGetOptimalRenderSize( backend.Device, mode, (display.x, display.y), out var size );
			optimal = (mode, display, new Vector2Int( size.Width, size.Height ), found);
		}

		render = optimal.Render;
		return optimal.Found;
	}

	bool EnsureTemporal( Mode mode, Vector2Int render, Vector2Int display, DlssOptions options )
	{
		var kind = mode == Mode.Dlss ? TemporalUpscalerKind.Dlss : TemporalUpscalerKind.Fsr3;
		if ( kind == TemporalUpscalerKind.Fsr3 ) options = DlssOptions.Default;
		if ( dispatchFailed && temporal is not null )
		{
			// What failed is the context for these settings and sizes: not made again until they change
			Log.Warning( $"Borealis.Vulkan: {temporal.Kind} failed to upscale; turning it off until the settings or the resolution change" );
			failed = (temporal.Kind, new Vector2Int( temporal.RenderSize.Width, temporal.RenderSize.Height ), new Vector2Int( temporal.DisplaySize.Width, temporal.DisplaySize.Height ), temporal.Options);
			dispatchFailed = false;
			DropTemporal();
		}
		dispatchFailed = false;

		if ( temporal is not null && temporal.Kind == kind && temporal.RenderSize == (render.x, render.y) && temporal.DisplaySize == (display.x, display.y) && temporal.Options == options ) return true;

		if ( failed == (kind, render, display, options) ) return false;

		DropTemporal();
		TemporalUpscaler.Message ??= ( severity, text ) =>
		{
			if ( severity >= 1 ) Log.Warning( $"Borealis.Vulkan: {text}" );
			else Log.Info( $"Borealis.Vulkan: {text}" );
		};

		try
		{
			temporal = TemporalUpscaler.Create( backend.Device, kind, (render.x, render.y), (display.x, display.y), options );
		}
		catch ( Exception e )
		{
			// Whatever the library or its loading throws, the frame renders without it
			Log.Warning( $"Borealis.Vulkan: {kind} couldn't be made: {e.Message}" );
			temporal = null;
		}

		failed = temporal is null ? (kind, render, display, options) : null;
		if ( temporal is not null && kind == TemporalUpscalerKind.Dlss && !describedDlss )
		{
			describedDlss = true;
			Log.Info( $"DLSS: {TemporalUpscaler.Description}" );
		}
		jitterIndex = 0;
		lastDispatch = -1;
		resetHistory = true;
		return temporal is not null;
	}

	void DropTemporal()
	{
		if ( temporal is null ) return;

		// What it recorded may still be on the GPU: a settings change, so a wait is fine
		backend.WaitIdle();
		temporal.Dispose();
		temporal = null;
	}

	void MakeTargets()
	{
		output = Target( output, DisplaySize, ImageFormat.RGBA16161616F, "Borealis.Vulkan upscaled colour" );
		depth = DepthTarget( depth, DisplaySize, "Borealis.Vulkan upscaled depth" );
		if ( depthTarget is null || depthTarget.ColorTarget != output || depthTarget.DepthTarget != depth )
		{
			depthTarget?.Dispose();
			depthTarget = RenderTarget.From( output, depth );
		}

		depthAttributes ??= RenderAttributes.CreateManaged();

		if ( Active == Mode.Fsr1 )
		{
			intermediate = Target( intermediate, DisplaySize, ImageFormat.RGBA16161616F, "Borealis.Vulkan FSR1 EASU" );
			easu ??= new ComputeShader( "shaders/passes/frame/fsr1_easu.shader" );
			rcas ??= new ComputeShader( "shaders/passes/frame/fsr1_rcas.shader" );
			easuAttributes ??= RenderAttributes.CreateManaged();
			rcasAttributes ??= RenderAttributes.CreateManaged();
		}

		if ( temporal is not null )
		{
			motionVectors = Target( motionVectors, RenderSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan motion vectors" );

			// The upscalers read depth alone (FidelityFX views it as D32), where the frame's has stencil
			if ( temporalDepth is null || temporalDepth.Width != RenderSize.x || temporalDepth.Height != RenderSize.y )
			{
				temporalDepth?.Dispose();
				temporalDepth = Texture.CreateRenderTarget().WithSize( RenderSize.x, RenderSize.y ).WithFormat( ImageFormat.D32 ).Create( "Borealis.Vulkan upscaler depth" );
			}

			if ( temporalDepthTarget is null || temporalDepthTarget.ColorTarget != motionVectors || temporalDepthTarget.DepthTarget != temporalDepth )
			{
				temporalDepthTarget?.Dispose();
				temporalDepthTarget = RenderTarget.From( motionVectors, temporalDepth );
			}

			if ( motionTarget is null || motionTarget.ColorTarget != motionVectors )
			{
				motionTarget?.Dispose();
				motionTarget = RenderTarget.From( motionVectors );
			}

			motionMaterial ??= Material.FromShader( "shaders/passes/frame/motion_vectors.shader" );
		}
	}

	static Texture Target( Texture existing, Vector2Int size, ImageFormat format, string name )
	{
		if ( existing is not null && existing.Width == size.x && existing.Height == size.y ) return existing;
		existing?.Dispose();
		return Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( format ).WithUAVBinding().Create( name );
	}

	static Texture DepthTarget( Texture existing, Vector2Int size, string name )
	{
		if ( existing is not null && existing.Width == size.x && existing.Height == size.y ) return existing;
		existing?.Dispose();
		return Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithDepthFormat().Create( name );
	}

	/// <summary>
	/// Upscales into display-size colour and depth after the viewmodel and switches subsequent stages to the unjittered
	/// viewport.
	/// Temporal upscalers take the vertical field of view in radians.
	/// </summary>
	public void Upscale( BorealisVulkanFrame frame, BorealisVulkanView view, Rect displayViewport, in GpuViewConstants upscaledConstants, float zNear, float verticalFov )
	{
		var renderViewport = view.Viewport;
		var color = frame.SceneColor;
		var sceneDepth = frame.SceneDepth;
		if ( color is null || output is null ) return;

		// The temporal inputs at the render size: camera motion from depth (through the frame's depth chain and last frame's
		// projection), drawn with the scene's constants
		var temporalReady = false;
		if ( temporal is not null && sceneDepth is not null && motionTarget is not null )
		{
			// The depth copied first, into the motion vectors' target (the resolve writes depth alone)
			Graphics.RenderTarget = temporalDepthTarget;
			Graphics.Viewport = renderViewport;
			Graphics.Clear( Color.Transparent, false, true, true );
			depthAttributes.Set( SourceDepth, sceneDepth );
			depthAttributes.SetCombo( "D_MSAA", false );
			depthAttributes.SetCombo( "D_UPSCALE", false );
			Graphics.Blit( DepthResolve, depthAttributes );

			Graphics.RenderTarget = motionTarget;
			Graphics.Viewport = renderViewport;
			Graphics.Clear( Color.Transparent, true, false, false );
			Graphics.Blit( motionMaterial );
			temporalReady = true;
		}

		// The depth first, into the output's target (the resolve writes depth alone), before the colour fills the output
		if ( sceneDepth is not null )
		{
			Graphics.RenderTarget = depthTarget;
			Graphics.Viewport = displayViewport;
			Graphics.Clear( Color.Transparent, false, true, true );
			depthAttributes.Set( SourceDepth, sceneDepth );
			depthAttributes.SetCombo( "D_MSAA", frame.Multisampled );
			depthAttributes.SetCombo( "D_UPSCALE", true );
			depthAttributes.Set( "OutputToSourceScale", new Vector2( (float)RenderSize.x / DisplaySize.x, (float)RenderSize.y / DisplaySize.y ) );
			Graphics.Blit( DepthResolve, depthAttributes );
		}

		Graphics.RenderTarget = null;
		switch ( Active )
		{
			case Mode.Fsr1:
				Fsr1( color, renderViewport, displayViewport );
				break;

			case Mode.Fsr3:
			case Mode.Dlss:
				if ( !temporalReady ) backend.StretchBlit( color, renderViewport, output, displayViewport );
				else if ( !Temporal( color, zNear, verticalFov ) )
				{
					dispatchFailed = true;
					backend.StretchBlit( color, renderViewport, output, displayViewport );
				}
				break;

			default:
				backend.StretchBlit( color, renderViewport, output, displayViewport );
				break;
		}

		view.Viewport = displayViewport;
		frame.Upscaled( output, depth, upscaledConstants, view );
	}

	static Material depthResolve;
	static Material DepthResolve => depthResolve ??= Material.FromShader( "shaders/passes/frame/depthresolve.shader" );

	/// <summary>Make the materials upscaling draws with, on the main thread at startup: frames draw on the render thread.</summary>
	internal static void WarmUp()
	{
		_ = DepthResolve;
		motionMaterial ??= Material.FromShader( "shaders/passes/frame/motion_vectors.shader" );
	}

	/// <summary>Made outside any block, with the rest of a frame's materials (materials can't be made while drawing).</summary>
	public static void Prepare() => _ = DepthResolve;

	void Fsr1( Texture color, Rect renderViewport, Rect displayViewport )
	{
		var lowSize = new Vector2( renderViewport.Width, renderViewport.Height );
		var fullSize = new Vector2( displayViewport.Width, displayViewport.Height );
		var groups = new Vector2Int( ((int)fullSize.x + Fsr1TileSize - 1) / Fsr1TileSize, ((int)fullSize.y + Fsr1TileSize - 1) / Fsr1TileSize );
		if ( groups.x <= 0 || groups.y <= 0 ) return;

		easuAttributes.Set( FsrInput, color );
		easuAttributes.Set( FsrOutput, intermediate );
		easuAttributes.Set( FsrInputViewportSize, lowSize );
		easuAttributes.Set( FsrInputSize, lowSize );
		easuAttributes.Set( FsrOutputSize, fullSize );
		easu.DispatchWithAttributes( easuAttributes, groups.x * 64, groups.y, 1 );

		rcasAttributes.Set( FsrInput, intermediate );
		rcasAttributes.Set( FsrOutput, output );
		rcasAttributes.Set( FsrInputViewportSize, fullSize );
		rcasAttributes.Set( FsrInputSize, fullSize );
		rcasAttributes.Set( FsrOutputSize, fullSize );
		rcasAttributes.Set( FsrRcasAttenuation, (1.0f - sharpness) * 2.0f );
		rcas.DispatchWithAttributes( rcasAttributes, groups.x * 64, groups.y, 1 );
	}

	bool Temporal( Texture color, float zNear, float verticalFov )
	{
		// Wall-clock time between dispatches, clamped as native's (a hitch decays the history hard for one frame otherwise)
		var now = RealTime.NowDouble;
		var delta = lastDispatch < 0 ? 16.6f : Math.Clamp( (float)((now - lastDispatch) * 1000.0), 1.0f, 100.0f );
		lastDispatch = now;

		var settings = new TemporalUpscaler.Frame
		{
			JitterX = Jitter.x,
			JitterY = Jitter.y,
			Sharpness = sharpness,
			FrameTimeDeltaMs = delta,
			CameraNear = zNear,
			CameraFovVertical = verticalFov,
			Reset = resetHistory,
		};

		resetHistory = false;
		return backend.UpscaleTemporal( temporal, color, temporalDepth, motionVectors, output, settings );
	}

	public void Dispose()
	{
		DropTemporal();
		ReleaseTargets();
	}

	// Nothing kept while the frame doesn't upscale
	void ReleaseTargets()
	{
		if ( output is null && motionVectors is null ) return;
		depthTarget?.Dispose();
		motionTarget?.Dispose();
		temporalDepthTarget?.Dispose();
		output?.Dispose();
		intermediate?.Dispose();
		depth?.Dispose();
		motionVectors?.Dispose();
		temporalDepth?.Dispose();
		depthTarget = motionTarget = temporalDepthTarget = null;
		output = intermediate = depth = motionVectors = temporalDepth = null;
	}
}
