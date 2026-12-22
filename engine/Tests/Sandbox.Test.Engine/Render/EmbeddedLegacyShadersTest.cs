using Borealis.Slang;
using System;
using System.IO;

namespace RenderTests;

/// <summary>
/// The legacy shader include set (core/shaders/legacy) doesn't ship as files: engine2 embeds it (ShaderProc), and compiles
/// read it from there where the folder isn't on disk (<see cref="LegacyShaders.Embedded"/>).
/// </summary>
[TestClass]
public class EmbeddedLegacyShadersTest
{
	static string Shaders => Path.Combine( Environment.CurrentDirectory, "core", "shaders" );

	static string Legacy
	{
		get
		{
			var legacy = Path.Combine( Shaders, LegacyShaders.Folder );
			if ( !Directory.Exists( legacy ) ) Assert.Inconclusive( $"No legacy include set at {legacy}" );
			return legacy;
		}
	}

	/// <summary>Every file in the folder is in engine2 as it is, found by its include name in either case and slash.</summary>
	[TestMethod]
	public void EveryLegacyFileIsEmbedded()
	{
		var legacy = Legacy;
		var files = Directory.EnumerateFiles( legacy, "*", SearchOption.AllDirectories ).ToList();
		Assert.IsTrue( files.Count > 100, $"{files.Count} legacy files" );

		foreach ( var file in files )
		{
			var name = Path.GetRelativePath( legacy, file ).Replace( '\\', '/' );
			var expected = File.ReadAllText( file );
			var embedded = NativeEngine.EngineGlue.GetLegacyShaderSource( name );
			Assert.IsNotNull( embedded, $"{name} isn't embedded: is engine2 built from these files?" );
			if ( embedded.StartsWith( '\uFEFF' ) ) embedded = embedded[1..];
			Assert.AreEqual( expected, embedded, $"{name} differs from the file: is engine2 built from these files?" );
		}

		Assert.AreEqual( File.ReadAllText( Path.Combine( legacy, "common", "pixel.hlsl" ) ), NativeEngine.EngineGlue.GetLegacyShaderSource( "COMMON\\Pixel.hlsl" ) );
		Assert.IsNull( NativeEngine.EngineGlue.GetLegacyShaderSource( "common/no_such_file.hlsl" ) );
		Assert.IsNull( NativeEngine.EngineGlue.GetLegacyShaderSource( "" ) );
	}

	/// <summary>An author's module on the legacy names: the unlit template as it shipped before it moved to sbox/*.slangh.</summary>
	const string AuthorsModule = """
		#include "sbox/pass.slangh"

		Mode( Forward );
		Mode( Depth );

		#include "common.fxc"
		#include "common/features.hlsl"
		#include "common/shared.hlsl"

		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
		};

		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};

		#if ( PROGRAM == VFX_PROGRAM_VS )
			#include "common/vertex.hlsl"

			[shader( "vertex" )] PixelInput MainVs( VertexInput i )
			{
				PixelInput o = ProcessVertex( i );
				return FinalizeVertex( o );
			}
		#endif

		#if ( PROGRAM == VFX_PROGRAM_PS )
			#include "common/pixel.hlsl"

			[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
			{
				return float4( 1, 1, 1, 1 );
			}
		#endif

		""";

	/// <summary>
	/// A module including legacy names compiles with its includes from engine2, whatever the legacy folder on disk has.
	/// </summary>
	[TestMethod, TestCategory( "Slow" )]
	public void LegacyIncludesCompileWithoutTheFolder()
	{
		_ = Legacy;
		Assert.IsNotNull( LegacyShaders.Embedded, "interop didn't set the embedded legacy set" );

		var native = Path.GetFullPath( Path.Combine( Environment.CurrentDirectory, NetCore.NativeDllPath ) );
		var slang = OperatingSystem.IsWindows() ? "slang.dll" : OperatingSystem.IsMacOS() ? "libslang.dylib" : "libslang.so";
		if ( !File.Exists( Path.Combine( native, slang ) ) ) Assert.Inconclusive( "The engine's Slang isn't built" );

		// The engine's shaders as a build ships them: every header and module but the legacy folder
		var folder = Path.Combine( Path.GetTempPath(), $"embedded-legacy-{Guid.NewGuid():N}" );
		var shaders = Path.Combine( folder, "core", "shaders" );
		var author = Path.Combine( folder, "author" );
		try
		{
			foreach ( var file in Directory.EnumerateFiles( Shaders, "*", SearchOption.AllDirectories ) )
			{
				var relative = Path.GetRelativePath( Shaders, file );
				if ( relative.StartsWith( LegacyShaders.Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( Path.GetExtension( file ).ToLowerInvariant() is not (".slang" or ".slangh" or ".h" or ".hlsl" or ".fxc") ) continue;
				var target = Path.Combine( shaders, relative );
				Directory.CreateDirectory( Path.GetDirectoryName( target ) );
				File.Copy( file, target );
			}

			Directory.CreateDirectory( author );
			var source = Path.Combine( author, "unlit.shader" );
			File.WriteAllText( source, AuthorsModule );
			// Whatever the folder has isn't read: a Steam install has it empty, and a broken file here would fail the compile
			var onDisk = Path.Combine( shaders, LegacyShaders.Folder, "common", "features.hlsl" );
			Directory.CreateDirectory( Path.GetDirectoryName( onDisk ) );
			File.WriteAllText( onDisk, "#error the legacy folder was read\n" );

			var compiler = new SlangCompiler( native, [shaders] );
			var module = PassModule.Read( source, [shaders] );
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel } )
			{
				var values = module.Combos( stage ).ToDictionary( c => c.Name, c => c.Min );
				Assert.IsTrue( compiler.CompilePass( module, stage, values ).Stage.Spirv.Length > 0, $"{stage}" );
			}

			Assert.AreEqual( File.ReadAllText( Path.Combine( Legacy, "common.fxc" ) ), LegacyShaders.ReadInclude( "common.fxc", [shaders] ) );
			Assert.AreEqual( File.ReadAllText( Path.Combine( Legacy, "common", "features.hlsl" ) ), LegacyShaders.ReadInclude( "common/features.hlsl", [shaders] ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
