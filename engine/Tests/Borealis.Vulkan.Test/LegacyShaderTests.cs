using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// The legacy include set (<see cref="LegacyShaders"/>, <c>core/shaders/legacy</c>): what old <c>.shader</c> source compiles
/// against stays as it is, the engine's own Slang doesn't see it, and an author's Slang that includes it is warned.
/// Compiles only; no device.
/// </summary>
[TestClass]
public class LegacyShaderTests
{
	/// <summary>Set to 1 to write the snapshot from today's headers, after checking the change against the shader corpus.</summary>
	const string Update = "SBOX_UPDATE_LEGACY_INTERFACE";

	static string Core()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => Directory.Exists( Path.Combine( r, "shaders", LegacyShaders.Folder ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		return core;
	}

	static string Native( string core )
	{
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		return native;
	}

	/// <summary>
	/// What a legacy compile sees (every declaration the legacy set and the engine headers it reaches make) matches the
	/// snapshot in Data/legacy_interface.txt. An engine header change that fails this changes what package shaders and VFX
	/// <c>.shader</c>s compile against: check it with the shader corpus (<c>SboxBuild shader-corpus</c>), keep the names
	/// they use (a shim in <c>legacy/sbox/embedded_end.slangh</c> for one the engine drops), then run this with
	/// SBOX_UPDATE_LEGACY_INTERFACE=1 to take the new snapshot.
	/// </summary>
	[TestMethod]
	public void WhatLegacySourceCompilesAgainstIsFrozen()
	{
		var core = Core();
		var snapshot = Path.Combine( Path.GetDirectoryName( Path.GetDirectoryName( core ) ), "engine", "Tests", "Borealis.Vulkan.Test", "Data", "legacy_interface.txt" );
		var actual = LegacyShaders.Interface( Path.Combine( core, "shaders" ) );
		if ( Environment.GetEnvironmentVariable( Update ) == "1" )
		{
			File.WriteAllText( snapshot, actual );
			return;
		}

		if ( !File.Exists( snapshot ) ) Missing.Content( $"No snapshot at {snapshot}" );
		var expected = File.ReadAllText( snapshot ).Replace( "\r\n", "\n", StringComparison.Ordinal );
		if ( expected == actual ) return;

		Assert.Fail( $"What legacy shader source compiles against changed (core/shaders/legacy and the engine headers it reaches):\n{Difference( expected, actual )}\n"
			+ $"Check the change with the shader corpus, then take a new snapshot with {Update}=1." );
	}

	/// <summary>The lines only one of the two has, under the file each is in, up to a screenful.</summary>
	static string Difference( string expected, string actual )
	{
		static Dictionary<string, List<string>> Sections( string text )
		{
			var sections = new Dictionary<string, List<string>>( StringComparer.Ordinal );
			var lines = new List<string>();
			foreach ( var line in text.Split( '\n' ) )
			{
				if ( line.StartsWith( "== ", StringComparison.Ordinal ) ) sections[line[3..]] = lines = [];
				else if ( line.Length > 0 ) lines.Add( line );
			}

			return sections;
		}

		var before = Sections( expected );
		var after = Sections( actual );
		var report = new List<string>();
		foreach ( var file in before.Keys.Union( after.Keys ).Order( StringComparer.Ordinal ) )
		{
			var gone = before.GetValueOrDefault( file ) ?? [];
			var now = after.GetValueOrDefault( file ) ?? [];
			var removed = gone.Except( now ).ToList();
			var added = now.Except( gone ).ToList();
			if ( removed.Count == 0 && added.Count == 0 && gone.Count == now.Count ) continue;
			report.Add( $"{file}{(!before.ContainsKey( file ) ? " (new)" : !after.ContainsKey( file ) ? " (gone)" : "")}:" );
			report.AddRange( removed.Select( l => "  - " + l.Trim() ) );
			report.AddRange( added.Select( l => "  + " + l.Trim() ) );
			if ( removed.Count == 0 && added.Count == 0 ) report.Add( "  (the same declarations in another order)" );
		}

		return string.Join( '\n', report.Take( 60 ) ) + (report.Count > 60 ? $"\n... and {report.Count - 60} more lines" : "");
	}

	const string Module = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "legacy_only.hlsl"
		RWStructuredBuffer<float> Output;
		[shader( "compute" )] [numthreads( 1, 1, 1 )] void MainCs() { Output[0] = LegacyOnly(); }
		""";

	/// <summary>
	/// A module in the engine's shaders folder can't include a legacy name; the same module anywhere else (an author's) can,
	/// as can one converted from a <c>.shader</c> wherever it is.
	/// </summary>
	[TestMethod]
	public void OnlyLegacySourceSeesTheLegacySet()
	{
		var core = Core();
		var native = Native( core );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-legacy-{Guid.NewGuid():N}" );
		var engine = Path.Combine( folder, "shaders" );
		var author = Path.Combine( folder, "author" );
		Directory.CreateDirectory( Path.Combine( engine, LegacyShaders.Folder ) );
		Directory.CreateDirectory( author );
		try
		{
			File.WriteAllText( Path.Combine( engine, LegacyShaders.Folder, "legacy_only.hlsl" ), "float LegacyOnly() { return 1; }\n" );
			string[] paths = [engine, Path.Combine( core, "shaders" )];
			var compiler = new SlangCompiler( native, paths );
			var values = new Dictionary<string, int>();

			var own = Path.Combine( engine, "own_module.shader" );
			File.WriteAllText( own, Module );
			Assert.ThrowsException<ShaderCompileException>( () => compiler.CompilePass( PassModule.Read( own, paths ), StageKind.Compute, values ) );

			var theirs = Path.Combine( author, "author_module.shader" );
			File.WriteAllText( theirs, Module );
			Assert.IsTrue( compiler.CompilePass( PassModule.Read( theirs, paths ), StageKind.Compute, values ).Stage.Spirv.Length > 0 );

			var converted = Path.Combine( engine, "converted_module.shader" );
			File.WriteAllText( converted, "// converted.shader as a pass module: Borealis.Vulkan draws this\n" + Module );
			Assert.IsTrue( compiler.CompilePass( PassModule.Read( converted, paths ), StageKind.Compute, values ).Stage.Spirv.Length > 0 );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>An author's module on the legacy names: the unlit template as it shipped before it moved to sbox/*.slangh.</summary>
	const string AuthorsModule = """
		#include "sbox/pass.slangh"

		Mode( Forward );
		Mode( Depth );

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
	/// An author's module on the legacy names compiles, with a warning for each legacy include naming what it forwards to.
	/// </summary>
	[TestMethod]
	public void AnAuthorsLegacyIncludeIsWarned()
	{
		var core = Core();
		var native = Native( core );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-legacy-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			var source = Path.Combine( folder, "unlit.shader" );
			File.WriteAllText( source, AuthorsModule );

			var shaders = Path.Combine( core, "shaders" );
			var warnings = new List<string>();
			var compiler = new SlangCompiler( native, [shaders] ) { Warning = w => { lock ( warnings ) warnings.Add( w ); } };
			var module = PassModule.Read( source, [shaders] );
			Assert.IsTrue( compiler.CompilePass( module, StageKind.Pixel, module.Combos( StageKind.Pixel ).ToDictionary( c => c.Name, c => c.Min ) ).Stage.Spirv.Length > 0 );

			var shared = warnings.SingleOrDefault( w => w.Contains( "\"common/shared.hlsl\"", StringComparison.Ordinal ) );
			Assert.IsNotNull( shared, string.Join( "\n", warnings ) );
			StringAssert.Contains( shared, "legacy shim for old .shader code" );
			StringAssert.Contains( shared, "sbox/shared.slangh" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
