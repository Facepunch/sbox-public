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

/// <summary>
/// Runs each test with a drawing device of its own and no engine.
/// </summary>
public abstract class DrawingTestBase
{
	private protected DrawingDevice device;
	LocalFileSystem fontFiles;
	string fixturePath;
	protected string corePath;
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
			Assert.IsTrue( PrecompiledShaderArchive.IsCompiled( source ), $"Rebuild the offline drawing shader: {shader}" );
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
		UIHost.BeginTexturePaint = ( texture, selected ) => DrawingTexturePaintContext.Begin( texture, selected ?? device );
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

	/// <summary>
	/// Load the fonts the game ships, instead of falling back to the system's.
	/// </summary>
	protected void LoadFonts()
	{
		fontFiles = new LocalFileSystem( corePath, makereadonly: true );
		FontManager.Instance.LoadAll( fontFiles, isMenu: true );
	}
}
