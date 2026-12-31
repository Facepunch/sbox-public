using Sandbox.AssetCompiler.Resources;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>A mesh's morph targets as the engine loads them: what moves them, and a texture of where they move vertices to.</summary>
sealed class CompiledMorphs
{
	/// <summary>The largest texture every GPU has room for.</summary>
	const int MaxAtlasSize = 4096;

	static readonly string[] bundleTypes = ["MORPH_BUNDLE_TYPE_POSITION_SPEED", "MORPH_BUNDLE_TYPE_NORMAL_WRINKLE"];

	/// <summary>The contents of the MRPH block.</summary>
	public Kv3Value Data { get; }

	/// <summary>The path the block has the texture at, ending in <c>.vtex</c>. It isn't compiled yet.</summary>
	public string TexturePath { get; }

	/// <summary>How many texels wide and high the texture is.</summary>
	public int TextureSize { get; }

	/// <summary>Its texels, four bytes each, that have to be kept as they are: linear and without mips.</summary>
	public byte[] Texels { get; }

	CompiledMorphs( MeshDescription description, IReadOnlyList<VertexMesh> meshes, string texturePath, Action<string> warning )
	{
		TexturePath = texturePath;
		var rules = new FlexRules( description.Mesh, description.MorphControls, description.MorphRules, warning );
		var deltas = new MorphDeltas( description, meshes );
		var halves = rules.Targets.SelectMany( x => x.IsSplit ? (IEnumerable<(string, string, MorphSide)>)
			[(x.Name + FlexRules.RightSuffix, x.Name, MorphSide.Right), (x.Name + FlexRules.LeftSuffix, x.Name, MorphSide.Left)] : [(x.Name, x.Name, MorphSide.Both)] ).ToArray();
		var targets = new MorphTarget[halves.Length];
		Parallel.For( 0, halves.Length, i =>
		{
			var (name, shape, side) = halves[i];
			if ( deltas.Of( shape, side ) is { } values ) targets[i] = new( name, values, deltas.Width, deltas.Height, description.Morphs );
		} );
		targets = [.. targets.Where( x => x is { Rectangles.Count: > 0 } )];

		var parts = targets.SelectMany( x => x.Rectangles.SelectMany( rectangle => bundleTypes.Select( ( _, bundle ) => (Target: x, Rectangle: rectangle, Bundle: bundle) ) ) ).ToArray();
		if ( AtlasPacker.Pack( [.. parts.Select( x => (x.Rectangle.Width, x.Rectangle.Height) )], MaxAtlasSize ) is not var (size, places) )
			throw new CompileException( $"Its {targets.Length} morphs move too many vertices to fit in a texture. Use fewer vertices, or fewer morphs" );

		TextureSize = size;
		Texels = new byte[size * size * 4];
		for ( var i = 0; i < parts.Length; i++ ) parts[i].Target.CopyTo( Texels, size, places[i], parts[i].Rectangle, parts[i].Bundle );

		var next = 0;
		var data = new Kv3ObjectValue( [] )
		{
			{ "m_nWidth", deltas.Width },
			{ "m_nHeight", deltas.Height },
			{ "m_nLookupType", "LOOKUP_TYPE_VERTEX_ID" },
			{ "m_nEncodingType", "ENCODING_TYPE_OBJECT_SPACE" },
			{ "m_bundleTypes", Kv3Format.List( bundleTypes, x => x ) },
			{ "m_morphDatas", Kv3Format.List( targets, x => new Kv3ObjectValue( [] ) { { "m_name", x.Name }, { "m_morphRectDatas", Kv3Format.List( x.Rectangles, rectangle => RectangleData( x, rectangle ) ) } } ) },
			{ "m_pTextureAtlas", Kv3Format.Resource( texturePath ) },
		};
		rules.Write( data );
		Data = data;

		Kv3Value RectangleData( MorphTarget target, TexelRect rectangle ) => new Kv3ObjectValue( [] )
		{
			{ "m_nXLeftDst", rectangle.X },
			{ "m_nYTopDst", rectangle.Y },
			{ "m_flUWidthSrc", rectangle.Width / (float)size },
			{ "m_flVHeightSrc", rectangle.Height / (float)size },
			{ "m_bundleDatas", Kv3Format.List( bundleTypes.Select( ( _, i ) => i ), bundle => BundleData( target, bundle, places[next++] ) ) },
		};

		Kv3Value BundleData( MorphTarget target, int bundle, (int X, int Y) place ) => new Kv3ObjectValue( [] )
		{
			{ "m_flULeftSrc", place.X / (float)size },
			{ "m_flVTopSrc", place.Y / (float)size },
			{ "m_offsets", Kv3Format.List( target.Offsets.Skip( bundle * 4 ).Take( 4 ), x => x ) },
			{ "m_ranges", Kv3Format.List( target.Ranges.Skip( bundle * 4 ).Take( 4 ), x => x ) },
		};
	}

	/// <summary>
	/// The morphs of a mesh, or null when it has none or nothing moves them. Its vertices are found by their number, counting on
	/// from one mesh to the next.
	/// </summary>
	internal static CompiledMorphs Create( MeshDescription description, IReadOnlyList<VertexMesh> meshes, string texturePath, Action<string> warning ) =>
		HasAny( description ) && meshes.Count > 0 ? new( description, meshes, texturePath, warning ) : null;

	internal static bool HasAny( MeshDescription description ) =>
		(description.MorphControls.Count > 0 || description.MorphRules.Count > 0) && description.Mesh.Shapes.Exists( x => x.Vertices.Length > 0 || x.NormalCorners.Length > 0 );
}
