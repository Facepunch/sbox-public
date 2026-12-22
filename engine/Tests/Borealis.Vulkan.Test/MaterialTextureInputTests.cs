using Borealis.Content;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Input textures as the material editor edits them (<see cref="MaterialSchema.Packs"/>, <see cref="MaterialSchema.KindOf"/>,
/// <see cref="MaterialSchema.ColourText"/>): every input of standard, glass, skin and foliage is in a pack the editor shows,
/// and writing each repo material's inputs back as the editor writes them compiles to the same data and generated
/// textures, byte for byte. Compiles nothing; no device.
/// </summary>
[TestClass]
public class MaterialTextureInputTests
{
	static readonly string[] Shaders = ["standard", "glass", "skin", "foliage"];

	static string ShaderFolder()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		return Path.Combine( core, "shaders" );
	}

	static PassModule Module( string name )
	{
		var shaders = ShaderFolder();
		return PassModule.Read( Path.Combine( shaders, name + ".shader" ), [shaders] );
	}

	/// <summary>Each feature state worth checking: none set, then each feature at its highest value.</summary>
	static IEnumerable<Dictionary<string, int>> States( PassModule module )
	{
		yield return new();
		foreach ( var feature in MaterialSchema.Read( module, new Dictionary<string, int>() ).Features )
			yield return new() { [feature.Name] = feature.Max };
	}

	[TestMethod]
	public void EveryInputIsInAPackAndEveryPackInputIsShown()
	{
		var failures = new List<string>();
		foreach ( var shader in Shaders )
		{
			var module = Module( shader );
			foreach ( var state in States( module ) )
			{
				var schema = MaterialSchema.Read( module, state );
				var where = $"{shader} {string.Join( ",", state.Select( s => $"{s.Key}={s.Value}" ) )}";
				Assert.IsTrue( schema.Packs.Count > 0, $"{where}: no packs" );

				foreach ( var input in schema.Properties.Where( p => p.Kind == MaterialSchema.PropertyKind.Texture ) )
					if ( schema.ChannelsOf( input.Name ) == 0 ) failures.Add( $"{where}: {input.Name} is in no pack" );

				foreach ( var name in schema.Packs.SelectMany( p => p.Channels ).SelectMany( c => c.Inputs ) )
					if ( schema.Find( name ) is not { Kind: MaterialSchema.PropertyKind.Texture } ) failures.Add( $"{where}: pack input {name} isn't a shown input" );
			}
		}

		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures.Take( 40 ) ) );
	}

	/// <summary>The native editor's constants read back as they were written: a colour quantized to 8 bits, a value as grey.</summary>
	[TestMethod]
	public void ConstantsAreWrittenAsTheNativeEditorWroteThem()
	{
		Assert.AreEqual( "[0.501961 0.501961 1.000000 0.000000]", MaterialSchema.ColourText( 0.5f, 0.5f, 1, 0 ) );
		Assert.AreEqual( "[1.000000 1.000000 1.000000 0.000000]", MaterialSchema.ColourText( 1, 1, 1, 0 ) );
		Assert.AreEqual( "[0.000000 0.000000 0.000000 1.000000]", MaterialSchema.ColourText( -1, 0, 0.001f, 2 ) );
		Assert.AreEqual( "[0.350000 0.350000 0.350000 0.000000]", MaterialSchema.ValueText( 0.35f ) );

		var schema = MaterialSchema.Read( Module( "standard" ), new Dictionary<string, int>() );
		Assert.AreEqual( MaterialSchema.InputKind.Default, schema.KindOf( "TextureRoughness", null ) );
		Assert.AreEqual( MaterialSchema.InputKind.Image, schema.KindOf( "TextureRoughness", "materials/a_rough.png" ) );
		Assert.AreEqual( MaterialSchema.InputKind.Value, schema.KindOf( "TextureRoughness", "[0.5 0.5 0.5 0]" ), "a grey for a one-channel input is a value" );
		Assert.AreEqual( MaterialSchema.InputKind.Colour, schema.KindOf( "TextureColor", "[0.5 0.5 0.5 0]" ), "a grey for a colour is a colour" );
		Assert.AreEqual( MaterialSchema.InputKind.Colour, schema.KindOf( "TextureNormal", "[0.501961 0.501961 1.000000 0.000000]" ) );
	}

	/// <summary>
	/// Every repo material of the four shaders, each input written back as the editor writes its kind (an image's path, a
	/// colour's or a value's constant), compiles to the same data and generated textures as the material does: an edit back
	/// to what a material has changes nothing. Constants the native editor didn't write (hand-written <c>[1 1 1 0]</c>) are
	/// the only ones written differently, and are counted apart.
	/// </summary>
	[TestMethod]
	public void InputsWrittenBackCompileByteForByte()
	{
		var modules = Shaders.ToDictionary( s => $"shaders/{s}.shader", Module, StringComparer.OrdinalIgnoreCase );

		// Most materials of a shader set the same few features: each state's inputs and schema are read once
		var states = new Dictionary<string, (MaterialInputs Inputs, MaterialSchema Schema)>();
		var failures = new List<string>();
		int materials = 0, inputs = 0, handWritten = 0, generated = 0;

		foreach ( var file in RepoMaterials() )
		{
			var text = File.ReadAllText( file );
			var source = VmatSource.Parse( text );
			if ( MaterialCompile.ShaderName( source.Shader ) is not { } shader || !modules.TryGetValue( shader, out var module ) ) continue;

			materials++;
			var stateKey = shader + string.Concat( source.Features.OrderBy( f => f.Key, StringComparer.Ordinal ).Select( f => $"|{f.Key}={f.Value}" ) );
			if ( !states.TryGetValue( stateKey, out var state ) ) states[stateKey] = state = (MaterialInputs.Read( module, source.Features ), MaterialSchema.Read( module, source.Features ));
			var (inputsRead, schema) = state;
			var edited = VmatText.Parse( text );
			foreach ( var input in schema.Properties.Where( p => p.Kind == MaterialSchema.PropertyKind.Texture ) )
			{
				var value = source.Value( input.Name );
				var kind = schema.KindOf( input.Name, value );
				if ( kind == MaterialSchema.InputKind.Default ) continue;
				inputs++;

				var v = VmatSource.Vector( value ?? "" );
				var written = kind switch
				{
					MaterialSchema.InputKind.Colour => MaterialSchema.ColourText( v[0], v[1], v[2], v[3] ),
					MaterialSchema.InputKind.Value => MaterialSchema.ValueText( v[0] ),
					_ => value.Replace( '\\', '/' ),
				};

				if ( kind != MaterialSchema.InputKind.Image && written != value )
				{
					handWritten++;
					continue;
				}

				edited = edited.Set( input.Name, written );
			}

			var relative = Path.GetRelativePath( GameFolder, file ).Replace( '\\', '/' );
			var before = MaterialCompile.Compile( source, relative, shader, inputsRead, _ => false );
			var after = MaterialCompile.Compile( VmatSource.Parse( edited.Text ), relative, shader, inputsRead, _ => false );
			generated += before.Generated.Count;

			if ( before.Data != after.Data ) failures.Add( $"{relative}: data differs" );
			if ( before.Generated.Count != after.Generated.Count ) { failures.Add( $"{relative}: {before.Generated.Count} textures, {after.Generated.Count} written back" ); continue; }
			for ( int i = 0; i < before.Generated.Count; i++ )
			{
				if ( before.Generated[i].Path != after.Generated[i].Path ) failures.Add( $"{relative}: {before.Generated[i].Path} became {after.Generated[i].Path}" );
				else if ( before.Generated[i].Definition != after.Generated[i].Definition ) failures.Add( $"{relative}: {before.Generated[i].Path}'s definition differs" );
			}
		}

		Assert.IsTrue( materials > 100, $"Only {materials} materials of the four shaders" );
		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures.Take( 40 ) ) );
		Assert.IsTrue( handWritten * 10 < inputs, $"{handWritten} of {inputs} inputs aren't written as the native editor wrote them" );
		Console.WriteLine( $"{materials} materials, {inputs} inputs ({handWritten} hand-written constants), {generated} generated textures" );
	}

	static string GameFolder
	{
		get
		{
			for ( var dir = new DirectoryInfo( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
				if ( Directory.Exists( Path.Combine( dir.FullName, "game", "core" ) ) ) return Path.Combine( dir.FullName, "game" );
			Assert.Inconclusive( "No game folder above the test assembly" );
			return null;
		}
	}

	static IEnumerable<string> RepoMaterials() => Directory.EnumerateFiles( GameFolder, "*.vmat", SearchOption.AllDirectories )
		.Where( f => !f.Contains( Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) )
		.Order( StringComparer.Ordinal );
}
