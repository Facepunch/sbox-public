using Borealis.Backend;
using Borealis.Source2;
using Borealis.Source2.Shaders;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// The engine's shaders that moved out of the top of <c>core/shaders</c> into folders by role (<see cref="ShaderAliases.Moved"/>):
/// each is where the table says and not where it was, and its old path, in every form the engine takes one, finds it.
/// </summary>
[TestClass]
public class ShaderMovesTests : GpuTest
{
	static string CoreShaders()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		return Path.Combine( core, "shaders" );
	}

	/// <summary>An old path in each form names the moved shader's new path in the same form; anything else comes back as it was.</summary>
	[TestMethod]
	public void OldPathsResolveToTheNewOnes()
	{
		var warnings = new List<string>();
		var warn = ShaderAliases.Warn;
		ShaderAliases.Warn = warnings.Add;
		try
		{
			Assert.AreEqual( "shaders/passes/frame/copytexture.shader", ShaderAliases.ResolveMoved( "shaders/copytexture.shader" ) );
			Assert.AreEqual( "/shaders/passes/frame/copytexture.shader_c", ShaderAliases.ResolveMoved( "/shaders/copytexture.shader_c" ) );
			Assert.AreEqual( "shaders/passes/frame/copytexture.shader", ShaderAliases.ResolveMoved( "copytexture" ), "a bare name is a shader under shaders/" );
			Assert.AreEqual( "shaders/passes/frame/copytexture.shader", ShaderAliases.ResolveMoved( "copytexture.shader" ) );
			Assert.AreEqual( "SHADERS/passes/lighting/gtao_cs.shader", ShaderAliases.ResolveMoved( "SHADERS/GTAO_CS.shader" ), "names are matched without case" );
			Assert.AreEqual( "game/core/shaders/passes/gpu_driven/borealis_hiz_cs.shader", ShaderAliases.ResolveMoved( "game/core/shaders/borealis_hiz_cs.shader" ) );

			// One that was in a folder of its own, matched folder and all
			Assert.AreEqual( "shaders/tools/gizmo/gizmo_line.shader", ShaderAliases.ResolveMoved( "shaders/gizmo/gizmo_line.shader" ) );
			Assert.AreEqual( "shaders/tools/gizmo/gizmo_line.shader", ShaderAliases.ResolveMoved( "gizmo/gizmo_line" ) );
			Assert.AreEqual( "shaders\\tools/debug/screen_texture.shader_c", ShaderAliases.ResolveMoved( "shaders\\Debug\\screen_texture.shader_c" ) );
			Assert.AreSame( "shaders/gizmo_line.shader", ShaderAliases.ResolveMoved( "shaders/gizmo_line.shader" ), "only the whole old path" );

			// Through Resolve too, which every lookup of a shader's source by name takes; complex still stands for standard
			Assert.AreEqual( "shaders/passes/frame/copytexture.shader", ShaderAliases.Resolve( "shaders/copytexture.shader" ) );
			Assert.AreEqual( "shaders/standard.shader", ShaderAliases.Resolve( "shaders/complex.shader" ) );

			// Not moved: the same string back
			foreach ( var same in new[] { "shaders/standard.shader", "shaders/passes/frame/copytexture.shader", "postprocess/copytexture.shader", "shaders/postprocess/pp_uber.shader", "", null } )
				Assert.AreSame( same, ShaderAliases.ResolveMoved( same ), same );
		}
		finally
		{
			ShaderAliases.Warn = warn;
		}

		// Once per name, however it was written
		Assert.IsTrue( warnings.All( w => w.Contains( "has moved to", StringComparison.Ordinal ) ), string.Join( "\n", warnings ) );
		Assert.IsTrue( warnings.Count( w => w.Contains( "copytexture", StringComparison.Ordinal ) ) <= 1, string.Join( "\n", warnings ) );
	}

	/// <summary>A path that didn't move costs no allocation: every shader lookup asks.</summary>
	[TestMethod]
	public void APathThatDidntMoveAllocatesNothing()
	{
		string[] paths = ["shaders/standard.shader", "shaders/passes/frame/copytexture.shader_c", "copytexture_not", "postprocess/pp_uber", "materials/dev/x.vmat"];
		for ( int i = 0; i < 100; i++ ) foreach ( var path in paths ) ShaderAliases.ResolveMoved( path );

		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( int i = 0; i < 1000; i++ ) foreach ( var path in paths ) ShaderAliases.ResolveMoved( path );
		Assert.AreEqual( 0, GC.GetAllocatedBytesForCurrentThread() - before );
	}

	/// <summary>Every moved shader is at its new path and nothing is left at its old one; none moved onto another's name.</summary>
	[TestMethod]
	public void MovedShadersAreWhereTheTableSays()
	{
		var shaders = CoreShaders();
		var problems = new List<string>();
		foreach ( var (name, now) in ShaderAliases.Moved )
		{
			if ( !File.Exists( Path.Combine( shaders, now + ".shader" ) ) ) problems.Add( $"{name}: no {now}.shader" );
			if ( File.Exists( Path.Combine( shaders, name + ".shader" ) ) ) problems.Add( $"{name}: still at the top of core/shaders" );
			if ( !string.Equals( Path.GetFileName( now ), Path.GetFileName( name ), StringComparison.OrdinalIgnoreCase ) ) problems.Add( $"{name}: renamed to {now}, not only moved" );
			if ( ShaderAliases.Names.ContainsKey( name ) ) problems.Add( $"{name}: also a name standing for another shader" );
		}

		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
	}

	/// <summary>The shader library finds a moved shader by its old path, bare name and compiled name: the same shader as by its new path.</summary>
	[TestMethod]
	public void TheLibraryLoadsAMovedShaderByItsOldPath()
	{
		using var backend = new BackendDevice( Device, ShaderFileTests.Files );
		var now = backend.Shaders.Load( "shaders/passes/frame/copytexture.shader" );
		if ( now is null ) Missing.Content( "copytexture isn't compiled" );

		var warn = ShaderAliases.Warn;
		ShaderAliases.Warn = _ => { };
		try
		{
			Assert.AreSame( now, backend.Shaders.Load( "shaders/copytexture.shader" ) );
			Assert.AreSame( now, backend.Shaders.Load( "shaders/copytexture.shader_c" ) );
			Assert.AreSame( now, backend.Shaders.Load( "copytexture" ) );
		}
		finally
		{
			ShaderAliases.Warn = warn;
		}
	}
}
