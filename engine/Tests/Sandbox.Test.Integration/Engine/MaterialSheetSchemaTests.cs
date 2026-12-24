using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Borealis.Slang;
using Editor;

namespace EngineTests;

/// <summary>
/// The material sheet lists what the native material editor listed for every material in the repository: its shader is
/// found as a compile finds it, and the sheet's properties (<see cref="MaterialSchema.EditorOrder"/>) are the variables the
/// editor's description names (<see cref="MaterialEditorDescription"/>, checked against the editor's own snapshots), each once.
/// </summary>
[TestClass]
public class MaterialSheetSchemaTests
{
	static string Game => Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" );

	/// <summary>A material's content folder and its path in it: <c>core</c>'s, or an addon's <c>Assets</c>.</summary>
	static (string Root, string Relative)? Locate( string file )
	{
		var path = file.Replace( '\\', '/' );
		var game = Game.Replace( '\\', '/' ).TrimEnd( '/' ) + "/";
		if ( path.StartsWith( game + "core/", StringComparison.OrdinalIgnoreCase ) ) return (game + "core", path[(game.Length + 5)..]);
		var assets = path.IndexOf( "/Assets/", StringComparison.OrdinalIgnoreCase );
		return assets < 0 ? null : (path[..(assets + 7)], path[(assets + 8)..]);
	}

	[TestMethod]
	public void EveryRepoMaterialListsWhatTheMaterialEditorListed()
	{
		var files = Directory.EnumerateFiles( Game, "*.vmat", SearchOption.AllDirectories )
			.Where( f => !f.Contains( Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) )
			.Select( f => (File: f, Place: Locate( f )) )
			.Where( f => f.Place is not null )
			.ToList();

		var failures = new List<string>();
		var noShader = new List<string>();
		var checkedStates = new HashSet<string>();
		foreach ( var (file, place) in files )
		{
			var material = VmatSource.Parse( File.ReadAllText( file ) );
			if ( SlangMaterialCompiler.ModuleOf( material.Shader ?? "", file, place.Value.Relative ) is not var (module, shader) )
			{
				noShader.Add( $"{place.Value.Relative} ({material.Shader})" );
				continue;
			}

			// One check per shader and feature state: materials share them
			var state = shader + "|" + string.Join( ";", material.Features.OrderBy( f => f.Key, StringComparer.Ordinal ).Select( f => $"{f.Key}={f.Value}" ) );
			if ( !checkedStates.Add( state ) ) continue;

			var schema = MaterialSchema.Read( module, material.Features );
			var listed = schema.EditorOrder().Select( l => l.Property.Name ).ToList();
			var described = MaterialEditorDescription.Write( schema ).Split( '\n' )
				.Where( l => l.StartsWith( "variable\t", StringComparison.Ordinal ) )
				.Select( l => l.Split( '\t' )[1] )
				.ToList();

			if ( listed.Count != listed.Distinct().Count() ) failures.Add( $"{place.Value.Relative}: a property is listed twice" );
			if ( !listed.OrderBy( n => n, StringComparer.Ordinal ).SequenceEqual( described.OrderBy( n => n, StringComparer.Ordinal ) ) )
				failures.Add( $"{place.Value.Relative}: lists {string.Join( ",", listed.Except( described ) )} and not {string.Join( ",", described.Except( listed ) )}" );
		}

		Assert.IsTrue( files.Count > 1000, $"Only {files.Count} materials found under {Game}" );
		Assert.IsTrue( checkedStates.Count > 20, $"Only {checkedStates.Count} shader states checked" );
		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures.Take( 30 ) ) );

		// Every material's shader is found, as every one compiles
		Assert.AreEqual( 0, noShader.Count, $"{noShader.Count} materials' shaders not found:\n{string.Join( "\n", noShader.Take( 30 ) )}" );
	}
}
