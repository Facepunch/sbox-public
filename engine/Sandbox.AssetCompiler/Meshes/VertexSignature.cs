using Borealis.Source2.Materials;
using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>What the shader of a material reads from vertices, which its compiled file says.</summary>
sealed record VertexSignature( IReadOnlyList<VertexInput> Inputs )
{
	public static VertexSignature Parse( string text ) => new( [.. Kv3TextSerializer.Parse( text ).Root.GetArray( "m_elems" ).Select( x => new VertexInput(
		x.GetString( "m_pName" ), x.GetString( "m_pSemantic" ), x.GetString( "m_pD3DSemanticName" ), x.GetInt( "m_nD3DSemanticIndex" ) ) )] );
}

/// <param name="Name">What the shader calls it, for messages.</param>
/// <param name="Semantic">What data it is, as shaders name that, or empty when it isn't from the mesh.</param>
/// <param name="Slot">The name and index the GPU matches it by.</param>
sealed record VertexInput( string Name, string Semantic, string Slot, int SlotIndex );

/// <summary>Finds materials meshes use. Every mesh of a model asks the same one, so that each is read once.</summary>
sealed class MeshMaterials( CompileContext context )
{
	readonly Dictionary<string, (VertexSignature Signature, bool IsHidden)> known = [];

	/// <summary>The .vmat a mesh's material is, or its name as one when there isn't any.</summary>
	/// <param name="folder">Somewhere else to look for it, or null.</param>
	public string Resolve( string material, string folder, Action<string> warning )
	{
		string name;
		try
		{
			name = ResourceNames.Fix( material, "vmat" );
		}
		catch ( ArgumentException )
		{
			warning( $"\"{material}\" can't be the name of a material" );
			return Sources.SourceMaterial.Error;
		}

		if ( Exists( name ) ) return name;
		if ( !string.IsNullOrWhiteSpace( folder ) )
		{
			var other = ResourceNames.Fix( $"{folder.TrimEnd( '/', '\\' )}/{name}", "vmat" );
			if ( Exists( other ) ) return other;
		}
		warning( $"Can't find the material {name}" );
		return name;
	}

	bool Exists( string name ) => context.Resolve( name ) is not null || context.Resolve( name + "_c" ) is not null;

	/// <summary>
	/// What a material needs of the mesh, or null when it can't be read, and whether it's one that map tools use for what
	/// isn't drawn.
	/// </summary>
	public (VertexSignature Signature, bool IsHidden) Find( string name, Action<string> warning )
	{
		lock ( known )
		{
			if ( known.TryGetValue( name, out var found ) ) return found;
			return known[name] = Read( name, warning );
		}
	}

	(VertexSignature, bool) Read( string name, Action<string> warning )
	{
		// Shaders rarely change what they read, so a mesh isn't out of date whenever its material is changed
		if ( context.ReadCompiled( name, orderOnly: true ) is not { } file )
		{
			if ( !context.Describing ) warning( $"The material {name} isn't compiled, so everything the mesh has is kept" );
			return (null, false);
		}

		var attributes = MaterialFile.Read( file.Data ).IntAttributes;
		var isHidden = attributes.GetValueOrDefault( "mapbuilder.nodraw" ) != 0 || attributes.GetValueOrDefault( "mapbuilder.occluder" ) != 0;
		var signature = SignatureOf( file.Data );
		if ( signature is null && context.ReadCompiled( Sources.SourceMaterial.Error, orderOnly: true ) is { } error ) signature = SignatureOf( error.Data );
		return (signature, isHidden);
	}

	static VertexSignature SignatureOf( byte[] material )
	{
		var strings = CompiledInfo.Read( material )?.Info?.Strings ?? [];
		var text = strings.Find( x => x.Name == "VSInputSignature" ).Value;
		return string.IsNullOrEmpty( text ) ? null : VertexSignature.Parse( text );
	}
}
