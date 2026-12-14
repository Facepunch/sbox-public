using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sandbox;
using Sandbox.Rendering;
using Sandbox.UI;
using Borealis.Content;
using Borealis.ShaderRuntime;
using System;
using System.IO;
using System.Linq;

namespace DesktopTests;

[TestClass]
[DoNotParallelize]
public class DrawingTests
{
	DrawingDevice device;
	LocalFileSystem fontFiles;
	string fixturePath;
	string corePath;
	static readonly string[] RequiredShaders =
	[
		"shaders/ui/ui_basic.shader_c", "shaders/ui/ui_cssbox.shader_c", "shaders/ui/ui_cssbox_batched.shader_c",
		"shaders/ui/ui_text.shader_c", "shaders/ui/ui_backdropfilter.shader_c", "shaders/ui/ui_filter.shader_c",
		"shaders/ui/ui_borderwrap.shader_c", "shaders/ui/ui_dropshadow.shader_c", "shaders/passes/frame/downsample_cs.shader_c",
		"shaders/passes/frame/text_gpufont_cs.shader_c"
	];

	[TestInitialize]
	public void Initialize()
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_TEST_GRAPHICS" ) != "1" ) Assert.Inconclusive( "Set SBOX_TEST_GRAPHICS=1 to run GPU drawing tests." );
		ThreadSafe.MarkMainThread();
		var files = ContentFiles.FindGame();
		Assert.IsTrue( files.Roots.Count > 0, "Core drawing shaders are required." );
		corePath = files.Roots[0];
		NativeLibraryPaths.Current = Path.GetFullPath( Path.Combine( files.Roots[0], "..", NativeLibraryPaths.Default ) );
		DLLImportResolver.SetupResolvers();
		fixturePath = Path.Combine( Path.GetTempPath(), "sbox-desktop-drawing", Guid.NewGuid().ToString( "N" ) );
		var content = Path.Combine( fixturePath, "content" );
		var cache = Path.Combine( fixturePath, "cache" );
		Directory.CreateDirectory( cache );
		foreach ( var shader in RequiredShaders )
		{
			var source = Path.Combine( corePath, shader );
			Assert.IsTrue( PrecompiledShaderArchive.HasProjection( source ), $"Rebuild the offline drawing shader: {shader}" );
			var target = Path.Combine( content, shader );
			Directory.CreateDirectory( Path.GetDirectoryName( target ) );
			File.Copy( source, target );
		}
		Assert.IsFalse( Directory.EnumerateFileSystemEntries( cache ).Any(), "Each test must start with an empty pipeline cache." );
		Assert.IsTrue( Directory.EnumerateFiles( content, "*", SearchOption.AllDirectories ).All( p => p.EndsWith( ".shader_c", StringComparison.Ordinal ) ), "Shader sources must not be available to the drawing device." );
		device = new DrawingDevice( new ContentFiles( content ), cache, presentation: false );
		device.Install();
		UIHost.GraphicsAvailable = () => true;
		UIHost.CreateCommands = _ => new BorealisPaintCommandList( device );
		UIHost.FrameCount = () => device.Frame;
		UIHost.DrawAttributes = () => device.Attributes;
		UIHost.UploadContext = () => new IntPtr( 1 );
		UIHost.BeginTexturePaint = (texture, selected) => DrawingTexturePaintContext.Begin( texture, selected ?? device );
		device.BeginFrame();
	}
	[TestCleanup]
	public void Cleanup()
	{
		try
		{
			if ( device is not null ) DependencyTests.AssertStandaloneProcess();
		}
		finally
		{
			if ( device is not null ) TextRendering.Shutdown();
			if ( fontFiles is not null ) FontManager.Instance.Clear( true );
			fontFiles?.Dispose();
			device?.Dispose();
			if ( fixturePath is not null && Directory.Exists( fixturePath ) ) Directory.Delete( fixturePath, recursive: true );
		}
	}

	[TestMethod]
	public void PaintAndReadPixelsWithoutLoadingTheEngine()
	{
		using var texture = Texture.CreateRenderTarget().WithSize( 64, 64 ).Create();
		using ( var painter = Painter.Begin( texture ) )
		{
			painter.Clear( Color.Blue );
			painter.Fill = Color.Red;
			painter.Rect( new Rect( 0, 0, 32, 64 ) );
		}
		var pixels = texture.GetPixels();
		Assert.AreEqual( Color.Red.ToColor32(), pixels[32 * 64 + 16] );
		Assert.AreEqual( Color.Blue.ToColor32(), pixels[32 * 64 + 48] );
	}

	[TestMethod]
	public void RoundedBoxesGradientsAndClipsUsePrecompiledVariants()
	{
		using var texture = Texture.CreateRenderTarget().WithSize( 128, 64 ).Create();
		using ( var painter = Painter.Begin( texture ) )
		{
			painter.Clear( Color.Black );
			painter.Fill = Fill.LinearGradient( Color.Red, Color.Blue );
			painter.Rect( new Rect( 8, 8, 48, 48 ), 12 );
			using ( painter.Scope() )
			{
				painter.Clip( new Rect( 80, 16, 32, 32 ), 8 );
				painter.Fill = Color.White;
				painter.Rect( new Rect( 64, 0, 64, 64 ) );
			}
		}
		var pixels = texture.GetPixels();
		Assert.AreEqual( Color.Black.ToColor32(), pixels[9 * 128 + 9], "Rounded box corners must expose the background." );
		var left = pixels[32 * 128 + 14];
		var right = pixels[32 * 128 + 50];
		Assert.IsTrue( left.r > left.b && right.b > right.r, "The gradient must transition from red to blue across the box." );
		Assert.AreEqual( Color.White.ToColor32(), pixels[32 * 128 + 96], "The clip interior must draw." );
		Assert.AreEqual( Color.Black.ToColor32(), pixels[32 * 128 + 72], "The clip must reject pixels outside its bounds." );
		Assert.AreEqual( Color.Black.ToColor32(), pixels[17 * 128 + 81], "The clip must preserve rounded corners." );
	}

	[TestMethod]
	public void TextOutlinesRenderWithPrecompiledShaders()
	{
		fontFiles = new LocalFileSystem( corePath, makereadonly: true );
		FontManager.Instance.LoadAll( fontFiles, isMenu: true );
		Assert.IsTrue( FontManager.Instance.FontFamilies.Contains( "Roboto" ), "Use the shipped font, not a system fallback." );
		using var texture = Texture.CreateRenderTarget().WithSize( 256, 64 ).Create();
		using ( var painter = Painter.Begin( texture ) )
		{
			painter.Clear( Color.Black );
			painter.TextStyle = new TextStyle( "Roboto", 32, Color.White );
			painter.Text( "Borealis 123", new Rect( 8, 8, 240, 48 ) );
		}
		var pixels = texture.GetPixels();
		Assert.IsTrue( pixels.Count( p => p.r > 200 && p.g > 200 && p.b > 200 ) > 150, "Text must produce visible glyph interiors." );
		Assert.IsTrue( pixels.Count( p => p.r > 10 && p.r < 240 ) > 50, "Text outlines must retain antialiased edges." );
		Assert.AreEqual( Color.Black.ToColor32(), pixels[0], "Text must not fill the background." );

		var scope = TextRendering.Scope.Default;
		scope.Text = "Borealis 123";
		scope.FontSize = 32;
		var textTexture = TextRendering.GetOrCreateTexture( scope );
		Assert.IsTrue( textTexture.GetPixels().Count( p => p.a > 200 ) > 150, "Rendering text into its own texture must also produce visible glyphs." );
	}

	[TestMethod]
	public void ImagesMipsAndSubrectangleReadbackPreservePixels()
	{
		using var texture = Texture.Create( 8, 8 ).WithData( Enumerable.Repeat( Color.Red.ToColor32(), 64 ).ToArray() ).WithMips().Finish();
		Assert.IsTrue( texture.GetPixels( 2 ).All( p => p.r > 250 && p.g < 3 && p.b < 3 && p.a > 250 ) );
		texture.Update( Enumerable.Repeat( Color.Blue.ToColor32(), 4 ).ToArray(), 2, 2, 2, 2 );
		var pixels = texture.GetPixels();
		Assert.AreEqual( Color.Blue.ToColor32(), pixels[2 * 8 + 2] );
		Assert.AreEqual( Color.Red.ToColor32(), pixels[0] );
		texture.Update( Enumerable.Repeat( Color.Blue.ToColor32(), 64 ).ToArray(), 0, 0, 8, 8 );
		Assert.IsTrue( texture.GetPixels( 2 ).All( p => p.r < 3 && p.g < 3 && p.b > 250 && p.a > 250 ), "Updating the base image should regenerate its mip chain." );
	}

	[TestMethod]
	public void TextureAdoptionKeepsTheSharedImageAlive()
	{
		using var source = Texture.Create( 2, 2 ).WithData( Enumerable.Repeat( Color.Green.ToColor32(), 4 ).ToArray() ).Finish();
		using var destination = Texture.Create( 1, 1 ).WithData( new[] { Color.Red.ToColor32() } ).Finish();
		_ = source.GetPixels();
		destination.CopyFrom( source );
		source.Dispose();
		device.BeginFrame();
		Assert.IsTrue( destination.GetPixels().All( p => p == Color.Green.ToColor32() ) );
	}

	[TestMethod]
	public void CachedPanelLayerPreservesPixelsWhenNextFramesSkipDrawing()
	{
		using var output = Texture.CreateRenderTarget().WithSize( 64, 64 ).Create();
		var commands = new BorealisPaintCommandList( device );
		var bounds = new Rect( 0, 0, 64, 64 );
		(int Hash, ulong Frame) cache = default;
		var layerDraws = 0;
		try
		{
			for ( var frame = 0; frame < 3; frame++ )
			{
				if ( frame > 0 ) device.BeginFrame();
				commands.Reset();
				using ( var painter = Painter.Begin( commands, bounds ) )
				{
					painter.ActiveContext.Batcher.SetViewport( bounds, null );
					using ( painter.Target( "cached-layer", bounds, 1, ref cache ) )
					{
						painter.Fill = Color.Red;
						painter.Rect( bounds );
						commands.AddAction( () => layerDraws++ );
					}
				}
				commands.Attributes.Set( "CachedLayer", new RenderTargetHandle { Name = "cached-layer" }.ColorTexture );
				device.Begin();
				try { device.Target( output ); commands.Execute(); }
				finally { device.End(); }

				var layer = device.Attributes.GetTexture( "CachedLayer" );
				Assert.IsNotNull( layer );
				Assert.AreEqual( Color.Red.ToColor32(), layer.GetPixels()[32 * 64 + 32], $"Cached layer lost its pixels on frame {frame}." );
				Assert.AreEqual( 1, layerDraws, "Unchanged panel layers should reuse their pixels without replaying their drawing." );
			}
		}
		finally { commands.DisposePainter(); }
	}

	[TestMethod]
	public void SeparateBackdropsReuseTheNamedFrameCapture()
	{
		using var output = Texture.CreateRenderTarget().WithSize( 96, 32 ).Create();
		var commands = new BorealisPaintCommandList( device );
		var bounds = new Rect( 0, 0, 96, 32 );
		var shareBackdrops = PainterBatcher.ShareBackdrops;
		try
		{
			PainterBatcher.ShareBackdrops = true;
			using ( var painter = Painter.Begin( commands, bounds ) )
			{
				painter.ActiveContext.Batcher.SetViewport( bounds, null );
				painter.Clear( Color.Red );
				var invert = new Painter.Filter { Invert = 1 };
				painter.FilterBackdrop( new Rect( 4, 4, 24, 24 ), invert, BorderRadii.Zero );
				painter.FilterBackdrop( new Rect( 68, 4, 24, 24 ), invert, BorderRadii.Zero );
			}
			Assert.AreEqual( 1, commands.FindResource<Painter.Context>().Batcher.FrameGrabs, "Non-overlapping backdrop draws should share one capture." );
			device.Begin();
			try { device.Target( output ); commands.Execute(); }
			finally { device.End(); }

			var pixels = output.GetPixels();
			var cyan = new Color32( 0, 255, 255, 255 );
			Assert.AreEqual( cyan, pixels[16 * 96 + 16], "The first backdrop should filter the captured red background." );
			Assert.AreEqual( cyan, pixels[16 * 96 + 80], "The second backdrop should find and reuse the same named capture." );
			Assert.AreEqual( Color.Red.ToColor32(), pixels[16 * 96 + 48], "Pixels outside the backdrop rectangles should stay unchanged." );
		}
		finally
		{
			PainterBatcher.ShareBackdrops = shareBackdrops;
			commands.DisposePainter();
		}
	}
}
