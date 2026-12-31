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
		// Not game/unittest: other test hosts make and delete materials there while this reads
		var files = Directory.EnumerateDirectories( Game )
			.Where( d => !Path.GetFileName( d ).Equals( "unittest", StringComparison.OrdinalIgnoreCase ) )
			.SelectMany( d => Directory.EnumerateFiles( d, "*.vmat", SearchOption.AllDirectories ) )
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

	/// <summary>A material in the game folder, as an asset that can be edited.</summary>
	sealed class EditableMaterial : MountAsset
	{
		public EditableMaterial( string name, string root, string relative ) : base( 1, null, null )
		{
			Name = name;
			Path = relative;
			RelativePath = relative;
			AbsolutePath = $"{root}/{relative}";
			AssetType = AssetType.Material;
		}

		public override bool HasSourceFile => true;
		public override bool IsProcedural => false;
	}

	/// <summary>
	/// A new material's sheet gives its shader picker the path of the shader the material uses. The picker looks that path up
	/// as an asset, and says "Missing Shader" for any other spelling of it.
	/// </summary>
	[TestMethod]
	public void NewMaterialShowsItsShaderInThePicker()
	{
		// The template the asset browser copies for a new material
		AssertPickerShows( new EditableMaterial( "default", "templates", "default.vmat" ), "standard.vfx", "shaders/standard.shader" );
	}

	/// <summary>
	/// A material naming its shader's compiled file (<c>shaders/standard.shader_c</c>), as many saved ones do, gives the
	/// picker the source file, and keeps the name it was saved with.
	/// </summary>
	[TestMethod]
	public void MaterialNamingACompiledShaderShowsItsSourceInThePicker()
	{
		var core = Game.Replace( '\\', '/' ).TrimEnd( '/' ) + "/core";
		AssertPickerShows( new EditableMaterial( "white", core, "materials/default/white.vmat" ), "shaders/standard.shader_c", "shaders/standard.shader" );
	}

	/// <summary>
	/// Opens <paramref name="asset"/>, whose file names its shader <paramref name="written"/>, in a sheet: its shader picker
	/// has <paramref name="shown"/>, and the material is as it was saved.
	/// </summary>
	static void AssertPickerShows( Asset asset, string written, string shown )
	{
		var previousTypes = Sandbox.Internal.GlobalToolsNamespace.EditorTypeLibrary;
		var root = new Sandbox.UI.RootPanel();
		MaterialSession session = null;

		try
		{
			ToolsDll.CreateEditorTypeLibrary();

			session = MaterialSession.Open( asset );
			Assert.IsNotNull( session, $"{asset.AbsolutePath} can't be edited" );
			Assert.IsTrue( session.HasSchema, session.SchemaError );
			Assert.AreEqual( written, session.Document.Shader, "The material names its shader another way than this tests" );

			var sheet = root.AddChild( new MaterialSheet( session ) );
			var box = sheet.Descendants.Single( x => x.HasClass( "shader" ) );
			var picker = box.Children.OfType<Sandbox.UI.BaseControl>().Single();

			Assert.AreEqual( shown, picker.Property.GetValue<string>(), "The picker shows a missing shader" );
			Assert.AreEqual( written, session.Document.Shader, "Showing the material changed its shader" );
			Assert.IsFalse( session.IsDirty, "Showing the material changed it" );
		}
		finally
		{
			root.Delete( true );
			session?.Release();
			Sandbox.Internal.GlobalToolsNamespace.EditorTypeLibrary = previousTypes;
			Sandbox.Internal.TypeLibrary.Editor = previousTypes;
		}
	}
}
