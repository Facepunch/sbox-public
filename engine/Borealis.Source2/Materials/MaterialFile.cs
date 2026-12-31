using Borealis.Source2.Models;
using Borealis.Source2.Resources;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;

namespace Borealis.Source2.Materials;

/// <summary>
/// A compiled material (<c>.vmat_c</c>): its shader and parameters, from the KV3 in its <c>DATA</c> block
/// (<c>CMaterialLayer</c>'s <c>m_intParams</c>, <c>m_floatParams</c>, <c>m_vectorParams</c>, <c>m_textureParams</c>
/// and attributes). Features (<c>F_*</c>) are int parameters; textures are compiled <c>.vtex</c> paths.
/// </summary>
/// <remarks>
/// Read as <c>CMaterial2::CreateMaterialFromResource</c> reads <c>MaterialResourceData_t</c>: a parameter named twice is
/// its first (<c>FindParamByName</c>), an attribute named twice its last (each one set over the one before), and the texture
/// parameters of the old grime shaders take the names they were renamed to.
/// </remarks>
public sealed class MaterialFile
{
	/// <summary>The material's own path.</summary>
	public string Name { get; init; }

	/// <summary>The shader, <c>shaders/complex.shader</c>.</summary>
	public string Shader { get; init; }

	/// <summary>Int parameters: features and int/bool constants.</summary>
	public IReadOnlyDictionary<string, int> Ints { get; init; }

	/// <summary>Float parameters.</summary>
	public IReadOnlyDictionary<string, float> Floats { get; init; }

	/// <summary>Vector parameters (four components).</summary>
	public IReadOnlyDictionary<string, float[]> Vectors { get; init; }

	/// <summary>Texture parameters: compiled texture paths by shader variable (<c>g_tColor</c>).</summary>
	public IReadOnlyDictionary<string, string> Textures { get; init; }

	/// <summary>Int attributes (<c>RepresentativeTextureWidth</c>...).</summary>
	public IReadOnlyDictionary<string, int> IntAttributes { get; init; }

	/// <summary>Float attributes.</summary>
	public IReadOnlyDictionary<string, float> FloatAttributes { get; init; }

	/// <summary>Vector attributes (four components).</summary>
	public IReadOnlyDictionary<string, float[]> VectorAttributes { get; init; }

	/// <summary>Texture attributes: compiled texture paths.</summary>
	public IReadOnlyDictionary<string, string> TextureAttributes { get; init; }

	/// <summary>String attributes.</summary>
	public IReadOnlyDictionary<string, string> StringAttributes { get; init; }

	/// <summary>The render attributes its shader reads (<c>m_renderAttributesUsed</c>).</summary>
	public IReadOnlyList<string> RenderAttributesUsed { get; init; }

	/// <summary>
	/// The shader version it was compiled for (<c>m_shaderVersion</c>), which shaders read as <c>Source( ShaderVersion )</c>:
	/// blendable's version 1 packs normal and roughness together, 0 is the older layout.
	/// </summary>
	public int ShaderVersion { get; init; }

	/// <summary>Read a material from its <c>.vmat_c</c> bytes.</summary>
	public static MaterialFile Read( byte[] data ) => FromRoot( ResourceFile.Read( data ).ReadData() );

	/// <summary>Read a material from its <c>DATA</c> block alone, as the material compiler writes it.</summary>
	public static MaterialFile ReadData( ReadOnlySpan<byte> block ) => FromRoot( ResourceFile.ReadObject( block ) );

	static MaterialFile FromRoot( Dictionary<string, object> root )
	{
		var attributes = Pairs( root, "m_intAttributes", "m_nValue", v => (int)Kv.Number( v ), first: false );
		var material = new MaterialFile
		{
			Name = root.Get( "m_materialName" ) as string,
			Shader = root.Get( "m_shaderName" ) as string,
			Ints = Pairs( root, "m_intParams", "m_nValue", v => (int)Kv.Number( v ), first: true ),
			Floats = Pairs( root, "m_floatParams", "m_flValue", v => (float)Kv.Number( v ), first: true ),
			Vectors = Pairs( root, "m_vectorParams", "m_value", Vector, first: true ),
			Textures = Pairs( root, "m_textureParams", "m_pValue", v => v as string, first: true, TextureRename ),
			IntAttributes = attributes,
			FloatAttributes = Pairs( root, "m_floatAttributes", "m_flValue", v => (float)Kv.Number( v ), first: false ),
			VectorAttributes = Pairs( root, "m_vectorAttributes", "m_value", Vector, first: false ),
			TextureAttributes = Pairs( root, "m_textureAttributes", "m_pValue", v => v as string, first: false ),
			StringAttributes = Pairs( root, "m_stringAttributes", "m_value", v => v as string, first: false ),
			RenderAttributesUsed = root.Get( "m_renderAttributesUsed" ) is object[] used ? used.OfType<string>().ToArray() : [],
			ShaderVersion = (int)Kv.Number( root.Get( "m_shaderVersion" ) ),
		};

		// Mirror BarkMaterialUpgrader for older foliage, including bark converted to foliage.
		var shader = NormalizeShaderName( material.Shader );
		if ( (shader is "bark.shader" or "foliage.shader") && root.Get( "m_intAttributes" ) is object[] )
			attributes.TryAdd( "VertexNeedsPropOrigin", 1 );

		return shader == "bark.shader" ? FromBark( material ) : material;
	}

	static string NormalizeShaderName( string shader )
	{
		var name = shader?.Replace( '\\', '/' ).ToLowerInvariant() ?? "";
		if ( name.StartsWith( "shaders/" ) ) name = name[8..];
		if ( name.EndsWith( ".shader_c" ) ) name = name[..^2];
		return name;
	}

	/// <summary>
	/// Load a legacy bark material as foliage, preserving its trunk animation setting.
	/// </summary>
	static MaterialFile FromBark( MaterialFile bark )
	{
		// The first value of a name, ints before floats before vectors, as native reads it
		float? First( string name ) => bark.Ints.TryGetValue( name, out var i ) ? i
			: bark.Floats.TryGetValue( name, out var f ) ? f
			: bark.Vectors.TryGetValue( name, out var v ) && v.Length > 0 ? v[0] : null;

		string[] replaced = ["F_BARK_ANIMATION", "g_flSpecularOcclusion", "F_FOLIAGE_ANIMATION", "g_flMinRoughness", "g_flNormalVariation"];
		Dictionary<string, T> Without<T>( IReadOnlyDictionary<string, T> values )
		{
			var kept = new Dictionary<string, T>( values, StringComparer.OrdinalIgnoreCase );
			foreach ( var name in replaced ) kept.Remove( name );
			return kept;
		}

		var ints = Without( bark.Ints );
		ints["F_FOLIAGE_ANIMATION"] = (int)(First( "F_BARK_ANIMATION" ) ?? 0) != 0 ? 2 : 0;
		var floats = Without( bark.Floats );
		floats["g_flMinRoughness"] = 0;
		floats["g_flNormalVariation"] = 0;
		floats["g_flSpecularOcclusion"] = First( "g_flSpecularOcclusion" ) ?? 0.5f;

		return new MaterialFile
		{
			Name = bark.Name,
			Shader = "shaders/foliage.shader",
			Ints = ints,
			Floats = floats,
			Vectors = Without( bark.Vectors ),
			Textures = bark.Textures,
			IntAttributes = bark.IntAttributes,
			FloatAttributes = bark.FloatAttributes,
			VectorAttributes = bark.VectorAttributes,
			TextureAttributes = bark.TextureAttributes,
			StringAttributes = bark.StringAttributes,
			RenderAttributesUsed = bark.RenderAttributesUsed,
			ShaderVersion = bark.ShaderVersion,
		};
	}

	/// <summary>Read a <c>.vmat_c</c> from disk.</summary>
	public static MaterialFile Load( string path ) => Read( File.ReadAllBytes( path ) );

	/// <summary>
	/// The material's value for a shader variable, as floats: an int, float or vector parameter by name, in that order as
	/// native finds them; null if it doesn't set one.
	/// </summary>
	public float[] Value( string name )
	{
		if ( scalars is { } cached && cached.TryGetValue( name, out var made ) ) return made;
		if ( Ints.TryGetValue( name, out var i ) ) return Scalars.GetOrAdd( name, [i] );
		if ( Floats.TryGetValue( name, out var f ) ) return Scalars.GetOrAdd( name, [f] );
		if ( Vectors.TryGetValue( name, out var v ) ) return v;
		return null;
	}

	// Cache scalar arrays for repeated constant writes. Callers share them like vector arrays. Made on first use: a
	// concurrent dictionary is a few hundred bytes to kilobytes, and most loaded materials never read a scalar this way.
	ConcurrentDictionary<string, float[]> scalars;
	ConcurrentDictionary<string, float[]> Scalars
		=> LazyInitializer.EnsureInitialized( ref scalars, static () => new ConcurrentDictionary<string, float[]>( 1, 4, StringComparer.OrdinalIgnoreCase ) );

	// Parameter and attribute names repeat across every material of a shader; each loaded material keeps its own copy
	// of them otherwise. Bounded, in case content makes up names without end.
	static readonly ConcurrentDictionary<string, string> names = new( StringComparer.Ordinal );
	const int MaxNames = 16384;

	static string Shared( string name )
	{
		if ( name.Length > 128 ) return name;
		if ( names.TryGetValue( name, out var shared ) ) return shared;
		return names.Count < MaxNames ? names.GetOrAdd( name, name ) : name;
	}

	/// <summary>The old grime shaders' texture parameters, under the names native loads them with.</summary>
	static string TextureRename( string name ) => name.ToLowerInvariant() switch
	{
		"g_tgrimecolor" => "g_tColor",
		"g_tgrimenormal" => "g_tNormal",
		"g_tgrimerma" => "g_tRma",
		_ => name,
	};

	/// <summary>A list of name and value pairs by name: the first of a name (<paramref name="first"/>) or the last.</summary>
	static Dictionary<string, T> Pairs<T>( Dictionary<string, object> root, string list, string valueKey, Func<object, T> convert, bool first, Func<string, string> rename = null )
	{
		if ( root.Get( list ) is not object[] entries ) return new Dictionary<string, T>( StringComparer.OrdinalIgnoreCase );
		var result = new Dictionary<string, T>( entries.Length, StringComparer.OrdinalIgnoreCase );
		foreach ( var entry in entries )
		{
			if ( entry is not Dictionary<string, object> pair || pair.Get( "m_name" ) is not string name ) continue;
			name = Shared( rename is null ? name : rename( name ) );
			if ( first ) result.TryAdd( name, convert( pair.Get( valueKey ) ) );
			else result[name] = convert( pair.Get( valueKey ) );
		}

		return result;
	}

	static float[] Vector( object value )
	{
		var result = new float[4];
		if ( value is object[] items )
		{
			for ( int i = 0; i < Math.Min( items.Length, 4 ); i++ ) result[i] = (float)Kv.Number( items[i] );
		}

		return result;
	}

	/// <inheritdoc/>
	public override string ToString() => Name;
}
