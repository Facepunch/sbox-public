using Editor;
using System;
using System.IO;

namespace EditorTests;

/// <summary>
/// "Upgrade to Slang" (<see cref="ShaderUpgrade"/>): telling a VFX shader from Slang by its content, finding a project's own
/// VFX shaders, and what each upgrade does: upgraded, upgraded with notes, or failed with the original as it was. The
/// module's compile is stood in for here (the shader compiler isn't started); Sandbox.Test.Integration compiles it for real.
/// </summary>
[TestClass]
public class ShaderUpgradeTests
{
	const string Vfx = """
		HEADER
		{
			Description = "A VFX shader";
		}

		MODES
		{
			Forward();
		}

		COMMON
		{
			#include "common/shared.hlsl"
		}

		VS
		{
			PixelInput MainVs( VertexInput i ) { return FinalizeVertex( ProcessVertex( i ) ); }
		}

		PS
		{
			float4 MainPs( PixelInput i ) : SV_Target0 { return 1; }
		}
		""";

	const string Surface = """
		import sbox.surface.v1;

		public struct Rock : ISurface
		{
			public void Evaluate( SurfaceInput i, inout SurfaceOutput o ) {}
		}
		""";

	const string Module = """
		#include "sbox/pass.slangh"

		Mode( Forward );

		#if ( PROGRAM == VFX_PROGRAM_PS )
		[shader( "pixel" )] float4 MainPs( float4 p : SV_Position ) : SV_Target0 { return 1; }
		#endif
		""";

	[TestMethod]
	public void VfxIsLegacyByItsBlocks()
	{
		Assert.IsTrue( ShaderUpgrade.IsLegacySource( Vfx ) );
		Assert.IsTrue( ShaderUpgrade.IsLegacySource( "MODES {\n\tForward();\n}\n" ), "a block's brace on its own line or not" );
		Assert.IsFalse( ShaderUpgrade.IsLegacySource( Surface ) );
		Assert.IsFalse( ShaderUpgrade.IsLegacySource( Module ) );
		Assert.IsFalse( ShaderUpgrade.IsLegacySource( "// MODES { in a comment isn't a block\nimport sbox.surface.v1;" ) );
		Assert.IsFalse( ShaderUpgrade.IsLegacySource( null ) );
	}

	static string Folder() => Directory.CreateTempSubdirectory( "shaderupgrade" ).FullName;

	// The raw literal takes the checkout's line endings (CRLF on Windows): match on LF
	static string WithGeometryStage => Vfx.ReplaceLineEndings( "\n" ).Replace( "PS\n{", "GS\n{\n\t[maxvertexcount( 3 )] void MainGs( triangle in PixelInput v[3], inout TriangleStream<PixelInput> s ) { }\n}\n\nPS\n{" );

	[TestMethod]
	public async Task UpgradeWritesTheModuleAndKeepsTheOriginal()
	{
		var folder = Folder();
		try
		{
			var shader = Path.Combine( folder, "plain.shader" );
			var crlf = Vfx.ReplaceLineEndings( "\r\n" );
			File.WriteAllText( shader, crlf );

			string compiled = null;
			var result = await ShaderUpgrade.UpgradeAsync( shader, compile: path => { compiled = File.ReadAllText( path ); return null; } );

			Assert.AreEqual( ShaderUpgrade.UpgradeKind.Upgraded, result.Kind, result.Message );
			Assert.AreEqual( shader, result.Path );
			Assert.AreEqual( 0, result.Notes.Count );
			Assert.IsNull( result.Errors );
			Assert.AreEqual( crlf, File.ReadAllText( ShaderUpgrade.LegacyPath( shader ) ), "the original is kept beside it, as it was" );

			var module = File.ReadAllText( shader );
			Assert.AreEqual( module, compiled, "the module is compiled where it was written" );
			Assert.IsFalse( ShaderUpgrade.IsLegacy( shader ), "the .shader is Slang now" );
			StringAssert.Contains( module, "#include \"sbox/pass.slangh\"" );
			StringAssert.Contains( module, "Mode( Forward );" );
			StringAssert.Contains( module, "MainPs" );
			Assert.IsFalse( module.Replace( "\r\n", "" ).Contains( '\n' ), "the module keeps the shader's line endings" );
			StringAssert.Contains( result.Message, "plain.shader.legacy" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public async Task GeometryStageIsDroppedWithANote()
	{
		var folder = Folder();
		try
		{
			var shader = Path.Combine( folder, "outline.shader" );
			File.WriteAllText( shader, WithGeometryStage );

			var result = await ShaderUpgrade.UpgradeAsync( shader, compile: _ => null );

			Assert.AreEqual( ShaderUpgrade.UpgradeKind.UpgradedWithNotes, result.Kind, result.Message );
			Assert.AreEqual( 1, result.Notes.Count );
			StringAssert.Contains( result.Notes[0], "geometry stage (GS) is dropped" );
			StringAssert.Contains( result.Message, "1 note" );
			var module = File.ReadAllText( shader );
			StringAssert.Contains( module, Sandbox.ShaderCompiler.PassConverter.NotePrefix + result.Notes[0], "the note stays in the module" );
			Assert.IsFalse( module.Contains( "MainGs" ), "the geometry stage's code is gone" );
			Assert.AreEqual( WithGeometryStage, File.ReadAllText( ShaderUpgrade.LegacyPath( shader ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public async Task CompileErrorPutsTheOriginalBack()
	{
		var folder = Folder();
		try
		{
			var shader = Path.Combine( folder, "broken.shader" );
			File.WriteAllText( shader, Vfx );

			var result = await ShaderUpgrade.UpgradeAsync( shader, compile: _ => "broken.shader(12): error 30015: undefined identifier 'g_vNope'\n  return g_vNope;\n         ^~~~~~ g_vNope" );

			Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, result.Kind );
			StringAssert.Contains( result.Message, "undefined identifier 'g_vNope'" );
			StringAssert.Contains( result.Errors, "error 30015" );
			Assert.AreEqual( Vfx, File.ReadAllText( shader ), "the VFX source is back in its place" );
			Assert.IsFalse( File.Exists( ShaderUpgrade.LegacyPath( shader ) ), "no kept source is left behind" );

			// Replacing an earlier upgrade's kept source, and failing: that kept source is put back too
			File.WriteAllText( ShaderUpgrade.LegacyPath( shader ), "kept from an earlier upgrade" );
			result = await ShaderUpgrade.UpgradeAsync( shader, overwrite: true, compile: _ => throw new InvalidOperationException( "the compiler fell over" ) );
			Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, result.Kind );
			StringAssert.Contains( result.Message, "the compiler fell over" );
			Assert.AreEqual( Vfx, File.ReadAllText( shader ) );
			Assert.AreEqual( "kept from an earlier upgrade", File.ReadAllText( ShaderUpgrade.LegacyPath( shader ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public async Task ShaderWithNoPixelStageIsNotConverted()
	{
		var folder = Folder();
		try
		{
			var shader = Path.Combine( folder, "vertexonly.shader" );
			var text = Vfx.ReplaceLineEndings( "\n" );
			text = text[..text.IndexOf( "PS\n{", StringComparison.Ordinal )];
			File.WriteAllText( shader, text );

			var compiles = 0;
			var result = await ShaderUpgrade.UpgradeAsync( shader, compile: _ => { compiles++; return null; } );

			Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, result.Kind );
			StringAssert.Contains( result.Message, "no pixel or compute stage" );
			Assert.AreEqual( 0, compiles );
			Assert.AreEqual( text, File.ReadAllText( shader ) );
			Assert.IsFalse( File.Exists( ShaderUpgrade.LegacyPath( shader ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public void CompileErrorGistSaysItOnce()
	{
		Assert.AreEqual( "error[E30015]: undefined identifier 'g_vNope'.",
			ShaderUpgrade.FirstLine( "error[E30015]: undefined identifier\n  return g_vNope;\n         ^~~~~~ undefined identifier 'g_vNope'." ) );
		Assert.AreEqual( "broken.shader(3): error: expected ';': before '}'",
			ShaderUpgrade.FirstLine( "broken.shader(3): error: expected ';'\n  }\n  ^ before '}'" ) );
		Assert.AreEqual( "just one line", ShaderUpgrade.FirstLine( "just one line" ) );
		Assert.AreEqual( "", ShaderUpgrade.FirstLine( null ) );
	}

	[TestMethod]
	public void FindLegacyListsTheProjectsOwnShaders()
	{
		var folder = Folder();
		try
		{
			void Write( string relative, string text )
			{
				var path = Path.Combine( folder, relative );
				Directory.CreateDirectory( Path.GetDirectoryName( path ) );
				File.WriteAllText( path, text );
			}

			Write( "Assets/shaders/water.shader", Vfx );
			Write( "Assets/shaders/fx/glow.shader", Vfx );
			Write( "Assets/shaders/rock.shader", Surface );
			Write( "Assets/shaders/old.shader.legacy", Vfx );
			Write( "Libraries/someone.lib/shaders/lib.shader", Vfx );
			Write( ".sbox/cloud/package/shaders/cloud.shader", Vfx );
			Write( "Code/bin/copy.shader", Vfx );

			var found = ShaderUpgrade.FindLegacy( folder ).Select( p => Path.GetRelativePath( folder, p ).Replace( '\\', '/' ) ).ToArray();

			CollectionAssert.AreEqual( new[] { "Assets/shaders/fx/glow.shader", "Assets/shaders/water.shader" }, found );
			Assert.AreEqual( 0, ShaderUpgrade.FindLegacy( Path.Combine( folder, "missing" ) ).Count );
			Assert.AreEqual( 0, ShaderUpgrade.FindLegacy( null ).Count );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public async Task SlangAndExistingFilesAreLeftAlone()
	{
		var folder = Directory.CreateTempSubdirectory( "shaderupgrade" ).FullName;
		try
		{
			var slangShader = Path.Combine( folder, "rock.shader" );
			File.WriteAllText( slangShader, Surface );
			Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, (await ShaderUpgrade.UpgradeAsync( slangShader )).Kind );

			var vfxShader = Path.Combine( folder, "plain.shader" );
			File.WriteAllText( vfxShader, Vfx );
			File.WriteAllText( ShaderUpgrade.LegacyPath( vfxShader ), "kept from an earlier upgrade" );
			var result = await ShaderUpgrade.UpgradeAsync( vfxShader );
			Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, result.Kind, "an earlier upgrade's kept source isn't replaced unless asked" );
			Assert.AreEqual( "kept from an earlier upgrade", File.ReadAllText( ShaderUpgrade.LegacyPath( vfxShader ) ) );
			Assert.AreEqual( Vfx, File.ReadAllText( vfxShader ) );

			Assert.IsTrue( ShaderUpgrade.IsLegacy( vfxShader ) );
			Assert.IsFalse( ShaderUpgrade.IsLegacy( slangShader ) );
			Assert.IsFalse( ShaderUpgrade.IsLegacy( ShaderUpgrade.LegacyPath( vfxShader ) ), "the kept source isn't a shader" );
			Assert.IsFalse( ShaderUpgrade.IsLegacy( Path.Combine( folder, "layers.shader" ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
