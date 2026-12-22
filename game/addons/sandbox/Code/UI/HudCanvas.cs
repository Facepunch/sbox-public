using Sandbox.Rendering;
using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// HUD layer with glow & scanline effects
/// </summary>
public sealed class HudCanvas : Panel, IPanelDraw
{
	/// <summary>
	/// The component that owns the effect settings
	/// </summary>
	public HudLayer Layer { get; set; }

	readonly List<HudSection> _sections = new();

	Texture _target;
	RenderTarget _renderTarget;
	CommandList _paintCommands;
	CameraComponent _camera;
	Material _material;

	// half resolution ping-pong targets for the glow blur
	Texture _glowA, _glowB;
	RenderTarget _glowATarget, _glowBTarget;
	Material _glowMaterial;

	/// <summary>
	/// Screen rects the sections draw into this frame
	/// </summary>
	readonly List<(HudSection Section, Rect Rect)> _regions = new();
	readonly List<Rect> _sectionRegions = new();

	/// <summary>
	/// The regions as separate areas of whole pixels, and where each one is in the target. The HUD covers little of the
	/// screen, so the target only holds these, one above the other. Empty means there is nothing to paint
	/// </summary>
	readonly List<(Rect Screen, Vector2 Offset)> _areas = new();

	/// <summary>
	/// Target sizes are a multiple of this, so a region that's animating doesn't make new ones every frame
	/// </summary>
	const int TargetStep = 128;

	/// <summary>
	/// Seconds the target stays bigger than it needs to be before it's shrunk
	/// </summary>
	const float ShrinkDelay = 3;

	RealTimeSince _sinceFilled;

	/// <summary>
	/// The part of the canvas being painted
	/// </summary>
	internal Rect PaintArea { get; private set; }

	bool _paintRecorded;

	/// <summary>
	/// Canvas size in whole pixels
	/// </summary>
	public Vector2 PixelSize => new( (int)Box.Rect.Width, (int)Box.Rect.Height );

	public HudCanvas()
	{
		Style.Position = PositionMode.Absolute;
		Style.Width = Length.Percent( 100 );
		Style.Height = Length.Percent( 100 );
		Style.PointerEvents = PointerEvents.None;
	}

	/// <summary>
	/// The section of type <typeparamref name="T"/>, added on first use unless <paramref name="create"/> is false (then null if there is none)
	/// </summary>
	public T Section<T>( bool create = true ) where T : HudSection, new()
	{
		foreach ( var section in _sections )
		{
			if ( section is T existing ) return existing;
		}

		if ( !create ) return null;

		var added = new T { Canvas = this };
		_sections.Add( added );
		_sections.Sort( ( a, b ) => a.Order.CompareTo( b.Order ) );
		return added;
	}

	public override void Tick()
	{
		base.Tick();

		if ( !Layer.IsValid() ) return;

		foreach ( var section in _sections )
			section.Tick();

		_regions.Clear();
		foreach ( var section in _sections )
		{
			_sectionRegions.Clear();
			section.GetCompositeRegions( _sectionRegions );
			foreach ( var region in _sectionRegions ) _regions.Add( (section, region) );
		}

		var size = PackAreas();
		if ( _areas.Count == 0 )
		{
			if ( _paintRecorded ) _paintCommands.Reset();
			_paintRecorded = false;
			return;
		}

		PaintTarget( size );
	}

	/// <summary>
	/// Work out <see cref="_areas"/> from the regions, and the target size they need
	/// </summary>
	Vector2 PackAreas()
	{
		_areas.Clear();

		foreach ( var (_, region) in _regions )
		{
			var area = Rect.Intersect( region, new Rect( 0, PixelSize ) );
			if ( area.Width <= 0 || area.Height <= 0 ) continue;

			// Even pixels, so the half resolution glow lines up with the screen
			area = Rect.FromPoints( new Vector2( RoundDown( area.Left, 2 ), RoundDown( area.Top, 2 ) ), new Vector2( RoundUp( area.Right, 2 ), RoundUp( area.Bottom, 2 ) ) );

			// Regions that overlap share an area. It grows to hold both, so it can reach one already checked
			for ( int i = 0; i < _areas.Count; i++ )
			{
				if ( !_areas[i].Screen.Overlaps( area ) ) continue;
				area.Add( _areas[i].Screen );
				_areas.RemoveAt( i );
				i = -1;
			}

			_areas.Add( (area, default) );
		}

		// Far enough apart that the glow of one doesn't blur into the next
		var gap = RoundUp( MathF.Max( Layer.GlowRadius * ScaleToScreen, 6 ), 2 ) + 4;

		var size = Vector2.Zero;
		for ( int i = 0; i < _areas.Count; i++ )
		{
			var screen = _areas[i].Screen;
			if ( i > 0 ) size.y += gap;
			_areas[i] = (screen, new Vector2( 0, size.y ) - screen.Position);
			size = new Vector2( MathF.Max( size.x, screen.Width ), size.y + screen.Height );
		}

		return new Vector2( RoundUp( size.x, TargetStep ), RoundUp( size.y, TargetStep ) );
	}

	static float RoundDown( float value, float step ) => MathF.Floor( value / step ) * step;
	static float RoundUp( float value, float step ) => MathF.Ceiling( value / step ) * step;

	void PaintTarget( Vector2 size )
	{
		var width = (int)size.x;
		var height = (int)size.y;

		if ( _target is not null && _target.Width == width && _target.Height == height ) _sinceFilled = 0;

		if ( _target is null || _target.Width < width || _target.Height < height || _sinceFilled > ShrinkDelay )
		{
			_target?.Dispose();
			_target = Texture.CreateRenderTarget().WithSize( width, height ).WithFormat( ImageFormat.RGBA16161616F ).Create();
			_renderTarget = RenderTarget.From( _target );
			_sinceFilled = 0;
		}

		width = _target.Width;
		height = _target.Height;

		_paintCommands ??= new CommandList( GetType().Name );

		var camera = Game.ActiveScene?.Camera;
		if ( camera != _camera )
		{
			_camera?.RemoveCommandList( _paintCommands );
			camera?.AddCommandList( _paintCommands, Stage.AfterViewmodel );
			_camera = camera;
		}

		_paintCommands.Reset();
		_paintRecorded = true;
		_paintCommands.Attributes.Set( "UIGammaOutput", true );
		_paintCommands.Attributes.Set( "UIFrameGrabEncoded", true );
		_paintCommands.SetRenderTarget( _renderTarget );

		using ( var painter = Painter.Begin( _paintCommands, new Rect( 0, 0, width, height ) ) )
		{
			painter.Clear( Color.Transparent );

			foreach ( var (screen, offset) in _areas )
			{
				using var area = painter.Scope();
				painter.Translate( offset );
				painter.Clip( screen );
				PaintArea = screen;

				foreach ( var section in _sections )
				{
					if ( !IsInArea( section, screen ) ) continue;

					using var _ = painter.Scope();
					section.PaintTint = Layer.CurrentTint;
					section.Paint( painter );
				}
			}
		}

		BlurGlow( width, height );

		_paintCommands.ClearRenderTarget();
	}

	bool IsInArea( HudSection section, Rect area )
	{
		foreach ( var region in _regions )
		{
			if ( region.Section == section && area.Overlaps( region.Rect ) ) return true;
		}

		return false;
	}

	void BlurGlow( int width, int height )
	{
		var glowWidth = Math.Max( 1, width / 2 );
		var glowHeight = Math.Max( 1, height / 2 );

		if ( _glowA is null || _glowA.Width != glowWidth || _glowA.Height != glowHeight )
		{
			_glowA?.Dispose();
			_glowB?.Dispose();
			_glowA = Texture.CreateRenderTarget().WithSize( glowWidth, glowHeight ).WithFormat( ImageFormat.RGBA16161616F ).Create();
			_glowB = Texture.CreateRenderTarget().WithSize( glowWidth, glowHeight ).WithFormat( ImageFormat.RGBA16161616F ).Create();
			_glowATarget = RenderTarget.From( _glowA );
			_glowBTarget = RenderTarget.From( _glowB );
		}

		_glowMaterial ??= Material.FromShader( "shaders/hud_glow.shader" );

		var reach = Layer.GlowRadius * ScaleToScreen * 0.5f;
		_paintCommands.Attributes.Set( "GlowReach", reach );

		_paintCommands.SetRenderTarget( _glowATarget );
		_paintCommands.Attributes.Set( "GlowSource", _target );
		_paintCommands.Attributes.Set( "GlowExtract", 1 );
		_paintCommands.Attributes.Set( "GlowStep", new Vector2( 1f / glowWidth, 0 ) );
		_paintCommands.Blit( _glowMaterial );

		_paintCommands.SetRenderTarget( _glowBTarget );
		_paintCommands.Attributes.Set( "GlowSource", _glowA );
		_paintCommands.Attributes.Set( "GlowExtract", 0 );
		_paintCommands.Attributes.Set( "GlowStep", new Vector2( 0, 1f / glowHeight ) );
		_paintCommands.Blit( _glowMaterial );
	}

	void IPanelDraw.Draw( PaintCommandList commands )
	{
		if ( !Layer.IsValid() || _areas.Count == 0 || _target is null || _glowB is null ) return;

		_material ??= Material.FromShader( "shaders/hud_composite.shader" );

		var scale = ScaleToScreen;
		var attributes = commands.Attributes;
		attributes.Set( "HudTexture", _target );
		attributes.Set( "HudInvSize", new Vector2( 1f / _target.Width, 1f / _target.Height ) );
		attributes.Set( "GlowTexture", _glowB );
		attributes.Set( "GlowStrength", Layer.GlowStrength );
		attributes.Set( "ScanlineIntensity", Layer.ScanlineIntensity );
		attributes.Set( "ScanlinePeriod", MathF.Max( 2, MathF.Round( Layer.ScanlinePeriod * scale ) ) );
		attributes.Set( "ScanlineThickness", Layer.ScanlineThickness );
		attributes.Set( "ScanlineSoftness", Layer.ScanlineSoftness );
		attributes.SetCombo( "D_BLENDMODE", BlendMode.Normal );

		// The glow is added onto what's behind the HUD
		attributes.GrabFrameTexture( "FrameBufferCopyTexture", PaintMipmapFilter.None );

		foreach ( var (screen, offset) in _areas )
		{
			attributes.Set( "HudOffset", offset );
			commands.DrawQuad( screen, _material, Color.White );
		}
	}

	public override void OnDeleted()
	{
		if ( _paintCommands is not null ) _camera?.RemoveCommandList( _paintCommands );
		_camera = null;
		_target?.Dispose();
		_glowA?.Dispose();
		_glowB?.Dispose();
		_target = _glowA = _glowB = null;

		base.OnDeleted();
	}
}
