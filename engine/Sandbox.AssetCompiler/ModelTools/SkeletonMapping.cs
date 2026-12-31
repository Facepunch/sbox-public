namespace Sandbox.AssetCompiler.ModelTools;

/// <param name="Chain">The limb it's part of ("chain_spine").</param>
/// <param name="Element">Which part ("Spine1").</param>
/// <param name="Bone">The bone it is, or empty if there isn't one.</param>
/// <param name="ParentElement">The part it's on, or empty.</param>
public readonly record struct MappedBone( string Chain, string Element, string Bone, string ParentElement );

/// <summary>Works out which of a skeleton's bones are which parts of a body, by their names.</summary>
public static class SkeletonMapping
{
	/// <summary>Where the kinds of skeleton and what their bones tend to be called are listed.</summary>
	public const string TypesPath = "tools/model_skeleton_types.txt";

	static readonly string[] left = ["left", "left_", "_left", "_l", "l_", "_lt", "lt_", "_lf", "lf_", "_l_end"];
	static readonly string[] right = ["right", "right_", "_right", "_r", "r_", "_rt", "rt_", "_r_end"];

	/// <summary>
	/// Every part of a kind of skeleton, each limb after the one it's on. Empty if there's no such kind.
	/// </summary>
	/// <param name="types">What's in <see cref="TypesPath"/>.</param>
	/// <param name="skeleton">The kind it is ("biped").</param>
	public static List<MappedBone> Map( Kv3Value types, string skeleton, IReadOnlyCollection<string> bones )
	{
		var mapped = new List<MappedBone>();
		var type = types.GetArray( "skeleton_list" ).FirstOrDefault( x => Same( x.GetString( "id" ), skeleton ) );
		var chains = type.GetArray( "chains" );
		var known = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var next = new Stack<(Kv3Value Chain, string Parent)>();
		foreach ( var chain in chains.Where( x => Same( x.GetString( "id" ), "root" ) ).Take( 1 ) ) Push( chain, "" );
		while ( next.TryPop( out var item ) )
		{
			var (chain, parent) = item;
			var id = chain.GetString( "id" );
			var sides = chain.GetString( "chain_side" ).ToLowerInvariant() switch { "left" => left, "right" => right, _ => [""] };
			foreach ( var element in chain.GetArray( "elements" ) )
			{
				var name = element.GetString( "id" );
				mapped.Add( new( id, name, Find( element, name, sides ), parent ) );
				parent = name;
			}
			foreach ( var child in chains )
			{
				if ( Same( child.GetString( "parent_chain" ), id ) ) Push( child, parent );
			}
		}
		return mapped;

		// A chain that's on itself is only gone through once
		void Push( Kv3Value chain, string parent )
		{
			if ( known.Add( chain.GetString( "id" ) ) ) next.Push( (chain, parent) );
		}

		string Find( Kv3Value element, string id, string[] sides )
		{
			if ( bones.FirstOrDefault( x => Same( x, id ) ) is { } exact ) return exact;

			foreach ( var alias in element.GetArray( "aliases" ).Select( x => x.AsString() ) )
			{
				foreach ( var side in sides )
				{
					if ( bones.FirstOrDefault( x => Same( x, side + alias ) || Same( x, alias + side ) ) is { } bone ) return bone;
				}
			}
			return "";
		}
	}

	static bool Same( string a, string b ) => string.Equals( a, b, StringComparison.OrdinalIgnoreCase );
}
