using Borealis;
using Borealis.Backend;
using Sandbox.UI;
using Sandbox.UI.Construct;
using PanelWindow = Editor.PanelWindow;

namespace Sandbox.BorealisLab;

/// <summary>
/// Borealis Lab's window: a panel app on the engine's own Borealis.Vulkan device, the lab presets listed beside the preset's
/// view. The view renders with a <see cref="RenderSystem"/> on the device's renderer services and shows through an engine
/// texture borrowing its target.
/// </summary>
internal sealed class LabWindowApp( LabPreset preset, int width, int height, bool scenes ) : PanelAppSystem
{
	PanelWindow window;
	LabView view;
	int exitCode = 1;

	// Posing skinned presets takes the animation system, which only the longer list of native modules starts
	protected override bool DrawsScenes => scenes;

	/// <summary>
	/// The preset in the window until it's closed, Escape is pressed or <c>-frames N</c> have been drawn.
	/// </summary>
	public static int Run( LabPreset preset, int width, int height, bool scenes )
	{
		var app = new LabWindowApp( preset, width, height, scenes );
		app.Run();
		return app.exitCode;
	}

	protected override void OnInitialized()
	{
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend borealis )
			throw new InvalidOperationException( "Borealis Lab's window needs the engine on Borealis.Vulkan" );

		window = new PanelWindow( $"Borealis Lab: {preset.Name}", new Vector2( width, height ), null, false, !Args.Has( "-novsync" ) )
		{
			AlwaysFullFrameRate = true,
			BackgroundColor = new Color( 0.08f, 0.09f, 0.11f ),
		};

		view = new LabView( borealis, preset, text => window.Title = text );
		window.Root.AddChild( new LabWindowPanel( window, view, scenes ) );
	}

	public override void Shutdown()
	{
		if ( view is not null ) exitCode = view.Finish();
		view = null;
		base.Shutdown();
	}
}

/// <summary>
/// The presets, grouped, beside the lab view. Left and Right (or Page Up and Page Down) step through them.
/// </summary>
internal sealed class LabWindowPanel : Panel
{
	const string Styles = """
		.lab { width: 100%; height: 100%; flex-direction: row; background-color: #15171c; color: #d8dbe2; font-family: Inter; font-size: 13px; pointer-events: all; }
		.sidebar { width: 240px; flex-shrink: 0; flex-direction: column; background-color: #1b1e24; border-right: 1px solid #2a2e36; pointer-events: all; }
		.presets { flex-grow: 1; flex-direction: column; overflow-y: scroll; padding: 8px 0; pointer-events: all; }
		.options { flex-shrink: 0; flex-direction: column; padding: 10px 14px; border-top: 1px solid #2a2e36; }
		.switchcontrol { pointer-events: all; }
		.heading { padding: 10px 14px 4px; font-size: 11px; font-weight: 700; color: #7c8494; text-transform: uppercase; }
		.preset { padding: 5px 14px; cursor: pointer; pointer-events: all; }
		.preset:hover { background-color: #262a33; }
		.preset.selected { background-color: #2f4a7a; color: #ffffff; }
		.preset.unavailable { color: #5a606c; cursor: default; }
		.preset.unavailable:hover { background-color: transparent; }
		.view { flex-grow: 1; background-size: 100% 100%; }
		""";

	readonly PanelWindow window;
	readonly LabView lab;
	readonly bool scenes;
	readonly Panel view;
	readonly Dictionary<LabPreset, Label> rows = new();

	public LabWindowPanel( PanelWindow window, LabView lab, bool scenes )
	{
		this.window = window;
		this.lab = lab;
		this.scenes = scenes;

		StyleSheet.Parse( Styles );
		AddClass( "lab" );

		var sidebar = Add.Panel( "sidebar" );
		var list = sidebar.Add.Panel( "presets" );
		foreach ( var group in LabPresets.All.GroupBy( x => x.Group ?? "Basics" ) )
		{
			list.Add.Label( group.Key, "heading" );
			foreach ( var preset in group )
			{
				var row = list.Add.Label( preset.Name, "preset" );
				if ( Available( preset ) ) row.AddEventListener( "onclick", () => lab.Show( preset ) );
				else
				{
					row.AddClass( "unavailable" );
					row.Tooltip = "Poses models: start with -scene-modules";
				}

				rows[preset] = row;
			}
		}

		// Presenting: waiting for the display, or as fast as it renders (-novsync starts it off)
		var options = sidebar.Add.Panel( "options" );
		options.AddChild( new SwitchControl { Label = "VSync", Value = window.VSync, OnValueChanged = on => window.VSync = on } );

		view = Add.Panel( "view" );
	}

	// Presets that pose models need the animation system
	bool Available( LabPreset preset ) => preset.Sequences.Length == 0 || scenes;

	public override void Tick()
	{
		base.Tick();

		var size = view.Box.Rect.Size;
		if ( size.x < 1 || size.y < 1 ) return;

		var texture = lab.Render( new Vector2Int( (int)size.x, (int)size.y ) );
		if ( view.Style.BackgroundImage != texture ) view.Style.BackgroundImage = texture;

		foreach ( var (preset, row) in rows ) row.SetClass( "selected", preset == lab.Preset );

		// Last, as closing the window takes these panels down
		if ( lab.Finished ) window.RequestClose();
	}

	public override void OnButtonEvent( ButtonEvent e )
	{
		if ( e.Pressed && Step( e.Button ) is var step && step != 0 )
		{
			if ( Next( step ) is { } next ) lab.Show( next );
			e.StopPropagation = true;
			return;
		}

		if ( e.Pressed && e.Button == "escape" )
		{
			window.RequestClose();
			e.StopPropagation = true;
			return;
		}

		base.OnButtonEvent( e );
	}

	static int Step( string button ) => button switch
	{
		"right" or "pagedown" => 1,
		"left" or "pageup" => -1,
		_ => 0,
	};

	// The preset step presets away from the shown one, past those this run can't show
	LabPreset Next( int step )
	{
		var all = LabPresets.All;
		var index = Array.IndexOf( all, lab.Preset );
		for ( var i = 1; i < all.Length; i++ )
		{
			var next = all[((index + step * i) % all.Length + all.Length) % all.Length];
			if ( Available( next ) ) return next;
		}

		return null;
	}
}

/// <summary>
/// A lab preset rendered on the engine's Borealis.Vulkan device, through its renderer services with a host of its own, into
/// a target an engine texture borrows for the UI. A fresh world, renderer and target for each preset.
/// </summary>
internal sealed class LabView
{
	readonly BorealisVulkanRenderBackend borealis;
	readonly BackendDevice device;
	readonly BackendRenderHost host;
	readonly BackendLabContent content;
	readonly Action<string> setTitle;
	readonly BorealisVulkanTitle title = new();

	LabWorld lab;
	RenderView view;
	RenderSystem renderer;
	ViewTarget target;
	Sandbox.Texture texture;
	LabPreset wanted;

	/// <summary>The preset shown.</summary>
	public LabPreset Preset { get; private set; }

	/// <summary>Whether <c>-frames N</c> have been drawn.</summary>
	public bool Finished => frames > 0 && frame >= frames;

	readonly int frames = Args.Int( "-frames", 0 );
	readonly List<double> frameTimes = new();
	long lastFrame;
	int frame;

	// -cut-seconds S: a camera cut every S seconds, between the preset's view and one looking away from it, so shadows leave
	// the view and come back new once they're evicted (2 s). -cut-mode orbit: to the far side and back. -frame-log path:
	// each frame's time and shadow work
	readonly float cutSeconds = Args.Float( "-cut-seconds", 0 );
	readonly bool orbitCut = Args.String( "-cut-mode" ) == "orbit";
	double nextCut = double.MaxValue;
	bool lookingAway;
	int cuts;
	System.IO.StreamWriter frameLog;

	public LabView( BorealisVulkanRenderBackend borealis, LabPreset preset, Action<string> setTitle )
	{
		this.borealis = borealis;
		this.setTitle = setTitle;
		device = borealis.Services;
		host = new BackendRenderHost( device );
		content = Hosted( () => new BackendLabContent( device ) );
		wanted = preset;

		if ( Args.String( "-frame-log" ) is { } path )
		{
			frameLog = new System.IO.StreamWriter( path );
			frameLog.WriteLine( "frame,ms,cut,away,shadow_views,shadow_draws,shadow_texels,shadow_resident_mb" );
		}

		Log.Info( "Borealis Lab: pick a preset, or Left/Right (Page Up/Down) to step through them" );
	}

	/// <summary>Show this preset from the next frame.</summary>
	public void Show( LabPreset preset ) => wanted = preset;

	/// <summary>
	/// Render this frame into a target of <paramref name="size"/> and return the engine texture showing it.
	/// </summary>
	public Sandbox.Texture Render( Vector2Int size )
	{
		// The device's frame starts before anything renders in it; the window's frame after finds it started
		borealis.FollowFrame();

		// Where the window's frame left the target, for Borealis to go on from
		if ( texture is not null ) BackendDevice.SetLayout( target.Color, borealis.LayoutOf( texture ) );

		var previous = RenderHost.Current;
		RenderHost.Current = host;
		bool cut;
		try
		{
			if ( wanted != Preset ) Load( wanted, size );
			else if ( target.Size != size ) Resize( size );

			if ( Preset.Orbit ) lab.MoveLights( RealTime.Now );
			cut = Cut();

			host.NextFrame();
			renderer.Render( lab.World, view, target );
		}
		finally
		{
			RenderHost.Current = previous;
		}

		var (handle, layout) = BackendDevice.Unwrap( target.Color );
		borealis.Borrow( texture, handle, layout );

		Count( cut );
		return texture;
	}

	void Load( LabPreset preset, Vector2Int size )
	{
		Release();
		Borealis.Shadows.ShadowMapper.ResetCache();

		Preset = preset;
		lab = LabWorld.Build( preset, content );
		PresetRun.SetShadowRange( lab );
		renderer = new RenderSystem();
		Resize( size );
		lookingAway = false;
		nextCut = cutSeconds > 0 ? RealTime.Now + cutSeconds : double.MaxValue;
		Log.Info( $"Borealis Lab: {preset.Name}" );
	}

	void Resize( Vector2Int size )
	{
		if ( target is not null )
		{
			device.Gpu.WaitIdle();
			texture?.Dispose();
			target.Dispose();
		}

		target = ViewTarget.Create( size, 1, TextureFormat.RGBA16161616F, renderer.DepthFormat, "Borealis Lab" );
		texture = Sandbox.Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( ImageFormat.RGBA16161616F ).Create( "Borealis Lab" );

		// Kept across a resize: where the camera is looking
		view ??= PresetRun.NewView( lab, size.x, size.y );
		view.Viewport = new Rect( 0, 0, size.x, size.y );
	}

	bool Cut()
	{
		if ( RealTime.Now < nextCut ) return false;

		lookingAway = !lookingAway;
		cuts++;
		nextCut = RealTime.Now + cutSeconds;
		lab.Aim( view, LabWorld.DefaultPitch, LabWorld.DefaultYaw + (lookingAway && orbitCut ? 180 : 0), lab.DefaultDistance * Args.Float( "-zoom", 1 ) );
		if ( lookingAway && !orbitCut ) view.Rotation = Rotation.From( -LabWorld.DefaultPitch, LabWorld.DefaultYaw + 180, 0 );
		return true;
	}

	void Count( bool cut )
	{
		frame++;
		var now = System.Diagnostics.Stopwatch.GetTimestamp();
		var ms = lastFrame == 0 ? 0 : System.Diagnostics.Stopwatch.GetElapsedTime( lastFrame, now ).TotalMilliseconds;
		if ( lastFrame != 0 ) frameTimes.Add( ms );
		lastFrame = now;

		var stats = renderer.Stats;
		title.Frame( $"Borealis Lab: {Preset.Name}", Sandbox.Rendering.ManagedFrameCounters.From( stats ), null, device, view.Position, setTitle );
		frameLog?.WriteLine( $"{frame},{ms:F3},{(cut ? 1 : 0)},{(lookingAway ? 1 : 0)},{stats.ShadowViews},{stats.ShadowDraws},{stats.ShadowTexels},{stats.ShadowResidentBytes / (1024.0 * 1024.0):F1}" );
	}

	void Release()
	{
		if ( renderer is null ) return;

		// The GPU may still be reading what's about to be freed
		device.Gpu.WaitIdle();
		texture?.Dispose();
		target?.Dispose();
		renderer.Dispose();
		texture = null;
		target = null;
		renderer = null;
		view = null;
	}

	/// <summary>
	/// Log the frame times and let go of everything, before the engine shuts down. The exit code: 1 with validation errors.
	/// </summary>
	public int Finish()
	{
		frameLog?.Dispose();
		frameLog = null;

		var summary = $"Borealis Lab: {frame} frames";
		if ( frameTimes.Count > 0 ) summary += $", median {frameTimes.Order().ElementAt( frameTimes.Count / 2 ):F2}ms";
		if ( cuts > 0 ) summary += $"; {cuts} camera cuts";
		Log.Info( summary );
		Console.WriteLine( summary );
		if ( renderer is not null ) Log.Info( $"Borealis Lab: {renderer.Stats}" );

		Hosted( () =>
		{
			Release();
			content.Dispose();
			return 0;
		} );

		return borealis.ValidationErrors > 0 ? 1 : 0;
	}

	T Hosted<T>( Func<T> make )
	{
		var previous = RenderHost.Current;
		RenderHost.Current = host;
		try
		{
			return make();
		}
		finally
		{
			RenderHost.Current = previous;
		}
	}
}
