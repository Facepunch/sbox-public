using System;
using System.Collections.Generic;
using Borealis.Vulkan;
using Sandbox.UI;

namespace EngineTests;

/// <summary>
/// The game window's frame in HDR (<see cref="BorealisVulkanWindow.Hdr"/>), forced where the display isn't in HDR: a float
/// target holding gamma-encoded values, the conversions a swap chain takes, and cameras drawing into it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class HdrWindowTests
{
	const int Size = 64;

	/// <summary>A hidden window on the process's device, drawing in HDR when asked.</summary>
	sealed class HdrWindow : IDisposable
	{
		readonly global::Borealis.Sdl.SdlWindow sdl;
		readonly bool ownsBackend;
		public readonly BorealisVulkanRenderBackend Backend;
		public readonly BorealisVulkanWindow Window;

		/// <param name="validation">On a device of its own that checks every call, rather than the process's.</param>
		public HdrWindow( bool validation = false )
		{
			TestGraphics.Require();
			if ( !global::Borealis.Sdl.Sdl.TryInit( out var error ) ) Assert.Inconclusive( error );
			ThreadSafe.MarkMainThread();
			BorealisVulkanWindow.ForceHdrForTests = true;
			sdl = new global::Borealis.Sdl.SdlWindow( new global::Borealis.Sdl.SdlWindowOptions { Title = "HDR window test", Width = Size, Height = Size, Hidden = true } );
			ownsBackend = validation;
			Backend = validation ? BorealisVulkanRenderBackend.Create( validation: true, presentation: true, frames: true ) : (BorealisVulkanRenderBackend)RenderBackend.Default;
			Window = new BorealisVulkanWindow( Backend, sdl.Handle, vsync: false );
		}

		public void Frame( HdrOutput? hdr, Action cameras, Action overlay )
		{
			Application.FrameCount++;
			Assert.IsTrue( Window.Update( new Vector2( Size, Size ), hdr ), "the window has a size" );
			Assert.IsTrue( Window.BeginFrame( Color.Black ), "an image to draw into" );
			try
			{
				cameras?.Invoke();
			}
			finally
			{
				Window.EndFrame( overlay ?? (static () => { }), screenshots: false );
			}

			Assert.IsTrue( Window.PresentFrame(), "presented" );
		}

		public void Dispose()
		{
			BorealisVulkanWindow.ForceHdrForTests = false;
			if ( ownsBackend ) Backend.StopFrameThread();
			Window.PresentAhead();
			Backend.Device.WaitIdle();
			Window.Dispose();
			if ( ownsBackend ) Backend.Dispose();
			sdl.Dispose();
		}
	}

	static Color[] ReadAll( Texture texture )
	{
		Graphics.FlushGPU();
		if ( texture.ImageFormat == ImageFormat.RGBA8888 ) return Array.ConvertAll( texture.GetPixels(), static x => x.ToColor() );

		var pixels = new Half[Size * Size * 4];
		texture.GetPixels( (0, 0, Size, Size), 0, 0, pixels.AsSpan(), ImageFormat.RGBA16161616F, (Size, Size) );
		var colors = new Color[Size * Size];
		for ( var i = 0; i < colors.Length; i++ ) colors[i] = new Color( (float)pixels[i * 4], (float)pixels[i * 4 + 1], (float)pixels[i * 4 + 2], (float)pixels[i * 4 + 3] );
		return colors;
	}

	static Color Read( Texture texture ) => ReadAll( texture )[Size / 2 * Size + Size / 2];

	static float Encode( float c ) => c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow( c, 1 / 2.4f ) - 0.055f;

	// SMPTE ST 2084
	static double Pq( double nits )
	{
		var y = Math.Pow( nits / 10000, 2610.0 / 16384 );
		return Math.Pow( (3424.0 / 4096 + 2413.0 / 128 * y) / (1 + 2392.0 / 128 * y), 2523.0 / 32 );
	}

	static void AssertColor( Color expected, Color actual, float tolerance, string what )
	{
		var off = Math.Max( Math.Abs( expected.r - actual.r ), Math.Max( Math.Abs( expected.g - actual.g ), Math.Abs( expected.b - actual.b ) ) );
		Assert.IsTrue( off <= tolerance, $"{what}: expected {expected}, got {actual}" );
	}

	/// <summary>
	/// White is shown at paper white, a highlight above it up to the headroom, and the SDR copy ends at white. Turning HDR
	/// off goes back to the 8-bit target.
	/// </summary>
	[TestMethod]
	public void TheFrameIsConvertedToTheDisplaysEncoding()
	{
		using var window = new HdrWindow();
		var hdr = new HdrOutput( 200, 4 );

		void Draw( float linear ) => window.Frame( hdr, null, () => Graphics.Clear( new Color( Encode( linear ), Encode( linear ), Encode( linear ) ) ) );

		foreach ( var (linear, shown) in new[] { (0.18f, 0.18f), (1.0f, 1.0f), (3.0f, 3.0f), (9.0f, 4.0f) } )
		{
			Draw( linear );
			Assert.AreEqual( ImageFormat.RGBA16161616F, window.Window.Target.ImageFormat );

			var nits = shown * 200;
			var scRgb = nits / 80;
			AssertColor( new Color( scRgb, scRgb, scRgb ), Read( window.Window.ConvertForTests( SwapChainColorSpace.ScRgb ) ), scRgb * 0.01f, $"{linear} in scRGB" );

			var pq = (float)Pq( nits );
			AssertColor( new Color( pq, pq, pq ), Read( window.Window.ConvertForTests( SwapChainColorSpace.Hdr10 ) ), 0.003f, $"{linear} in HDR10" );

			var sdr = Encode( Math.Min( linear, 1 ) );
			var standard = window.Window.StandardFrame();
			Assert.AreEqual( ImageFormat.RGBA8888, standard.ImageFormat );
			AssertColor( new Color( sdr, sdr, sdr ), Read( standard ), 1.5f / 255, $"{linear} in SDR" );
		}

		// A screenshot's copy, which leaves the one the swap chain shows alone
		using ( var screenshot = window.Window.Hdr10Frame() )
		{
			var pq = (float)Pq( 800 );
			AssertColor( new Color( pq, pq, pq ), Read( screenshot ), 0.003f, "a highlight in a screenshot" );
			Assert.AreNotSame( window.Window.PresentSource, screenshot );
		}

		window.Frame( null, null, () => Graphics.Clear( Color.White ) );
		Assert.IsNull( window.Window.Hdr );
		Assert.IsNull( window.Window.Hdr10Frame() );
		Assert.AreEqual( ImageFormat.RGBA8888, window.Window.Target.ImageFormat );
		Assert.AreSame( window.Window.Target, window.Window.StandardFrame() );
	}

	/// <summary>
	/// UI draws the same into an HDR window as into an SDR one: its transparency blends gamma-encoded, and what grabs the
	/// frame behind it reads that right. What adds light can go above white, where an 8-bit target stops.
	/// </summary>
	[TestMethod]
	[DataRow( "background-color: rgba( 255, 200, 80, 0.4 );" )]
	[DataRow( "background-color: rgba( 20, 40, 200, 0.5 ); border: 6px solid rgba( 255, 255, 255, 0.5 ); border-radius: 12px;" )]
	[DataRow( "background: linear-gradient( rgba( 255, 0, 0, 0.8 ), rgba( 0, 0, 255, 0.1 ) );" )]
	[DataRow( "backdrop-filter: blur( 4px ); background-color: rgba( 255, 255, 255, 0.2 );" )]
	[DataRow( "backdrop-filter: invert( 1 );" )]
	[DataRow( "backdrop-filter: brightness( 0.5 ) saturate( 2 );" )]
	[DataRow( "background-color: red; opacity: 0.5; filter: blur( 2px );" )]
	[DataRow( "background-color: rgba( 120, 160, 90, 0.7 ); mix-blend-mode: lighten;" )]
	[DataRow( "background-color: rgba( 120, 160, 90, 0.7 ); mix-blend-mode: multiply;" )]
	public void UIDrawsAsInSdr( string style )
	{
		using var window = new HdrWindow();
		var system = new UISystem();
		var root = new RootPanel( system ) { PanelBounds = new Rect( 0, 0, Size, Size ), RenderedManually = true };
		try
		{
			root.Style.Set( "width: 64px; height: 64px;" );
			var back = root.AddChild<Panel>();
			back.Style.Set( "position: absolute; left: 0px; top: 0px; width: 32px; height: 64px; background-color: rgb( 60, 140, 200 );" );
			var panel = root.AddChild<Panel>();
			panel.Style.Set( "position: absolute; left: 8px; top: 8px; width: 48px; height: 48px; " + style );
			root.Layout();
			root.BuildCommandList();

			Color[] Draw( HdrOutput? hdr )
			{
				window.Frame( hdr, null, () =>
				{
					Graphics.Clear( new Color( 0.4f, 0.3f, 0.2f ) );
					root.RenderManual();
				} );
				return ReadAll( window.Window.Target );
			}

			var sdr = Draw( null );
			var hdr = Draw( new HdrOutput( 200, 4 ) );
			Assert.AreNotEqual( sdr[0], sdr[Size / 2 * Size + Size / 2], "the panel draws" );
			for ( var i = 0; i < sdr.Length; i++ ) AssertColor( sdr[i], Color.Min( hdr[i], Color.White ), 4.0f / 255, $"{style} at {i % Size}, {i / Size}" );
		}
		finally
		{
			system.Clear();
		}
	}

	/// <summary>
	/// Everything an HDR window's frame does on a device that checks it: the linear target and back, the SDR copy read back
	/// before the present as a screenshot is, a resize, a brightness changed while an image is acquired ahead, the last frame
	/// presented again while the main thread is away, and going back to SDR.
	/// </summary>
	[TestMethod]
	public void AnHdrWindowPassesValidation()
	{
		if ( !BorealisVulkanFrameThread.Draws ) Assert.Inconclusive( "The render thread is off in this process" );
		using var hdrWindow = new HdrWindow( validation: true );
		var window = hdrWindow.Window;
		var backend = hdrWindow.Backend;
		var hdr = new HdrOutput( 200, 4 );
		using var view = new BorealisVulkanView( backend );

		void Draw( int size )
		{
			Assert.IsTrue( window.Update( new Vector2( size, size ), hdr ) );
			Assert.IsTrue( window.BeginFrame( Color.White ) );
			view.Target = RenderTarget.From( window.Target );
			view.Viewport = new Rect( 0, 0, size, size );
			window.Draw( view, () =>
			{
				window.BeginLinear();
				window.EndLinear();
			} );
			window.EndFrame( static () => { }, screenshots: false );
			var white = backend.ReadPixels( window.StandardFrame() )[0];
			Assert.IsTrue( white.r >= 254 && white.g >= 254 && white.b >= 254, $"white through the linear target and the SDR copy: {white}" );
			Assert.IsTrue( window.PresentFrame() );
		}

		var keepAfter = BorealisVulkanRenderBackend.KeepPresentingAfter;
		BorealisVulkanRenderBackend.KeepPresentingAfter = TimeSpan.FromMilliseconds( 10 );
		try
		{
			Draw( Size );
			Draw( Size * 2 );

			if ( BorealisVulkanRenderBackend.KeepPresenting )
			{
				Assert.IsTrue( backend.HandOverRenderFrame( window, static () => { } ), "handed over" );
				var clock = System.Diagnostics.Stopwatch.StartNew();
				while ( backend.FramesPresentedAgain == 0 && clock.Elapsed < TimeSpan.FromSeconds( 5 ) ) System.Threading.Thread.Sleep( 1 );
				Assert.IsTrue( backend.FramesPresentedAgain > 0, "presented again while the main thread was away" );
				backend.FollowFrame();
				Assert.IsTrue( window.AcquiredAhead );
			}

			hdr = hdr with { PaperWhite = 300 };
			Draw( Size * 2 );
			Assert.AreEqual( hdr, window.Hdr );
		}
		finally
		{
			BorealisVulkanRenderBackend.KeepPresentingAfter = keepAfter;
		}

		Assert.IsTrue( window.Update( new Vector2( Size, Size ) ) );
		Assert.IsTrue( window.Present( Color.White, true, static () => { } ) );
		Assert.IsNull( window.Hdr );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}

	/// <summary>
	/// A camera's frame in HDR: the same as SDR in the midtones, brighter than white in the highlights up to the headroom, and
	/// the same whether its post processing is drawn by the output copy or in its linear stage over the output.
	/// </summary>
	[TestMethod]
	public void CamerasDrawHighlightsAboveWhite()
	{
		using var window = new HdrWindow();
		var oldEnable = PostProcessSystem.EnablePostProcess;
		var oldUber = PostProcessSystem.UberOutput;
		PostProcessSystem.EnablePostProcess = true;
		var scene = new Scene();
		using var scope = scene.Push();
		var drawn = new List<CameraComponent>();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.ClearFlags = ClearFlags.All;
			var tonemapping = camera.GameObject.Components.Create<Tonemapping>();
			tonemapping.AutoExposureEnabled = false;
			var adjustments = camera.GameObject.Components.Create<ColorAdjustments>();

			Color Render( HdrOutput? hdr, Color background, bool uber = true )
			{
				PostProcessSystem.UberOutput = uber;
				camera.BackgroundColor = background;
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				scene.ExtractRender( drawn );
				window.Frame( hdr, () => scene.DrawRender( drawn, default, null ), null );
				return Read( window.Window.Target );
			}

			var hdr = new HdrOutput( 200, 4 );
			var sdrLevel = new HdrOutput( 200, 1 );
			var dim = new Color( 0.12f, 0.06f, 0.03f );
			var bright = new Color( 60, 30, 10 );

			foreach ( var mode in Enum.GetValues<Tonemapping.TonemappingMode>() )
			{
				tonemapping.Mode = mode;
				adjustments.Saturation = 0.8f;

				var sdrDim = Render( null, dim );
				AssertColor( sdrDim, Render( sdrLevel, dim ), 2.0f / 255, $"{mode}, dim, no headroom" );
				AssertColor( sdrDim, Render( hdr, dim ), 4.0f / 255, $"{mode}, dim" );
				AssertColor( Render( null, bright ), Render( sdrLevel, bright ), 2.0f / 255, $"{mode}, bright, no headroom" );

				var highlight = Render( hdr, bright );
				var peak = Math.Max( highlight.r, Math.Max( highlight.g, highlight.b ) );
				Assert.IsTrue( peak > 1.2f && peak <= Encode( 4 ) + 0.01f, $"{mode}: a highlight above white, within the headroom: {highlight}" );

				AssertColor( highlight, Render( hdr, bright, uber: false ), 0.01f, $"{mode}, bright, post processing in its stage" );
				AssertColor( Render( hdr, dim ), Render( hdr, dim, uber: false ), 0.01f, $"{mode}, dim, post processing in its stage" );
			}
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			PostProcessSystem.UberOutput = oldUber;
			scene.Destroy();
		}
	}

	static float Decode( float c ) => c <= 0.04045f ? c / 12.92f : MathF.Pow( (c + 0.055f) / 1.055f, 2.4f );

	/// <summary>
	/// Post processing in HDR changes the picture as it does in SDR, over edges between dark and very bright too: every pixel is
	/// the SDR one with its highlights stretched. Sharpening the stretched highlights would outline them in black.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void PostProcessingWorksInTheSdrRange( bool uber )
	{
		using var window = new HdrWindow();
		var oldEnable = PostProcessSystem.EnablePostProcess;
		var oldUber = PostProcessSystem.UberOutput;
		PostProcessSystem.EnablePostProcess = true;
		PostProcessSystem.UberOutput = uber;
		var scene = new Scene();
		using var scope = scene.Push();
		var drawn = new List<CameraComponent>();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.ClearFlags = ClearFlags.All;
			camera.BackgroundColor = new Color( 0.02f, 0.03f, 0.05f );
			camera.WorldPosition = new Vector3( -120, 0, 0 );
			var tonemapping = camera.GameObject.Components.Create<Tonemapping>();
			tonemapping.AutoExposureEnabled = false;
			tonemapping.Mode = Tonemapping.TonemappingMode.ACES;
			camera.GameObject.Components.Create<Sharpen>().Scale = 1;

			var cube = scene.CreateObject().Components.Create<ModelRenderer>();
			cube.Model = Model.Cube;
			cube.WorldRotation = Rotation.From( 20, 30, 0 );
			var sun = scene.CreateObject().Components.Create<DirectionalLight>();
			sun.WorldRotation = Rotation.From( 20, 10, 0 );
			sun.LightColor = Color.White * 20;

			Color[] Render( HdrOutput? hdr )
			{
				// A few frames: what the scene loads settles
				for ( var i = 0; i < 4; i++ )
				{
					scene.GameTick( 1.0 / 60 );
					scene.PreRender();
					scene.ExtractRender( drawn );
					window.Frame( hdr, () => scene.DrawRender( drawn, default, null ), null );
				}

				return ReadAll( window.Window.Target );
			}

			const float headroom = 4;
			var sdr = Render( null );
			var hdr = Render( new HdrOutput( 200, headroom ) );
			var bright = 0;
			var dark = 0;
			for ( var i = 0; i < sdr.Length; i++ )
			{
				var linear = new Vector3( Decode( sdr[i].r ), Decode( sdr[i].g ), Decode( sdr[i].b ) );
				var peak = Math.Max( linear.x, Math.Max( linear.y, linear.z ) );
				if ( peak > 0.9f ) bright++;
				if ( peak < 0.1f ) dark++;

				// Near white one step of the 8-bit frame is a big one once stretched
				if ( peak > 0.8f ) continue;
				linear *= MathF.Pow( 1 - (1 - MathF.Pow( headroom, -4 )) * MathF.Pow( peak, 4 ), -0.25f );
				AssertColor( new Color( Encode( linear.x ), Encode( linear.y ), Encode( linear.z ) ), hdr[i], 4.0f / 255, $"{i % Size}, {i / Size}, SDR {sdr[i]}" );
			}

			Assert.IsTrue( bright > 50 && dark > 50, $"the cube is bright on a dark background: {bright} bright pixels, {dark} dark" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			PostProcessSystem.UberOutput = oldUber;
			scene.Destroy();
		}
	}
}
