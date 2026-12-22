using Sandbox.Engine;
using Sandbox.Internal;
using System;
using System.IO;
using System.Linq;

namespace ShaderGraphTests;

[TestClass]
public class ShaderGraphTest
{
	/// <summary>Generate the Asset Browser template through the built-in tool and compile every surface pass.</summary>
	[TestMethod]
	public async Task ShaderCompilation()
	{
		var previousTypes = GlobalToolsNamespace.EditorTypeLibrary;
		var previousProject = Project.Current;
		var root = Directory.CreateTempSubdirectory( "shadergraph_" );
		try
		{
			ToolsDll.CreateEditorTypeLibrary();
			using var loader = new PackageLoader( "shadergraph_test", GetType().Assembly ) { ToolsMode = true };
			using var enroller = loader.CreateEnroller( "shadergraph_test" );
			Project.Clear();
			Project.AddFromFile( "addons/tools/.sbproj" );
			var tool = Project.AddFromFile( "editor/ShaderGraph/.sbproj" );
			await Project.SyncWithPackageManager();
			if ( !await Project.CompileAsync() )
				Assert.Fail( $"Editor projects failed to compile.\n{string.Join( Environment.NewLine, Project.GetCompileDiagnostics() )}" );

			enroller.LoadPackage( tool.Package.FullIdent );
			loader.Tick();
			var assemblies = enroller.GetLoadedAssemblies();
			foreach ( var loaded in assemblies )
				GlobalToolsNamespace.EditorTypeLibrary.AddAssembly( loaded.Assembly, true );

			// Use the same public entry point as headless graph authoring.
			var tools = assemblies.Select( x => x.Assembly.GetType( "Editor.ShaderGraph.GraphTools" ) ).Single( t => t != null );
			var generate = tools.GetMethod( "Generate", [typeof( string )] );
			var config = Path.Combine( root.FullName, ".sbproj" );
			File.WriteAllText( config, """{ "Title": "ShaderGraph", "Type": "game", "Org": "local", "Ident": "shadergraph_test", "Schema": 1 }""" );
			Project.Current = Project.AddFromFile( config );
			var assets = root.CreateSubdirectory( "Assets" );

			foreach ( var name in new[] { "ShaderGraph", "Test Surface-1" } )
			{
				var graph = Path.Combine( assets.FullName, name + ".shdrgrph" );
				File.Copy( "templates/default.shdrgrph", graph );
				var source = (string)generate.Invoke( null, [graph] );
				StringAssert.Contains( source, "import sbox.surface.v1;" );
				StringAssert.Contains( source, "public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )" );
				StringAssert.Contains( source, name == "ShaderGraph" ? "public struct Graph_ShaderGraph_" : "public struct Graph_TestSurface1_" );
				Assert.IsFalse( Editor.ShaderUpgrade.IsLegacySource( source ) );

				// Both names use the same surface. Compile the one that needs a sanitized identifier.
				if ( name == "ShaderGraph" ) continue;
				var shader = Path.ChangeExtension( graph, ".shader" );
				File.WriteAllText( shader, source );
				var errors = await Editor.ShaderUpgrade.CompileSurfaceAsync( shader );
				Assert.IsNull( errors, errors );
			}
		}
		finally
		{
			GlobalToolsNamespace.EditorTypeLibrary = previousTypes;
			Sandbox.Internal.TypeLibrary.Editor = previousTypes;
			Project.Clear();
			Project.Current = previousProject;
			root.Delete( true );
		}
	}
}
