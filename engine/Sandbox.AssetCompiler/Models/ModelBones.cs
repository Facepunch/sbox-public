using Sandbox.AssetCompiler.Physics;

namespace Sandbox.AssetCompiler.Models;

/// <summary>A bone of a model that's being put together.</summary>
sealed class ModelBone( string name, in Transform local )
{
	public string Name { get; internal set; } = name;

	/// <summary>Relative to its parent.</summary>
	public Transform Local { get; internal set; } = local;

	public ModelBone Parent { get; internal set; }

	public List<ModelBone> Children { get; } = [];

	/// <summary>Stays in the model though nothing's on it.</summary>
	public bool IsKept { get; set; }

	/// <summary>In the model's space.</summary>
	public Transform World => Parent is null ? Local : Parent.World.ToWorld( Local );
}

/// <summary>A model's skeleton: the bones of its document, and those of the files its meshes are from.</summary>
sealed class ModelBones
{
	/// <summary>What sides of a body are called at the end of a bone's name, in the order they're looked for.</summary>
	static readonly (string Left, string Right)[] sides =
	[
		("_l", "_r"), ("_L", "_R"), ("_l", "_r1"), ("_L", "_R1"), ("_left", "_right"), ("_Left", "_Right"), ("_LEFT", "_RIGHT"),
		("_lt", "_rt"), ("_lf", "_rt"), ("_LT", "_RT"), ("_LF", "_RT")
	];

	readonly Dictionary<string, ModelBone> byName = new( StringComparer.OrdinalIgnoreCase );

	public List<ModelBone> Roots { get; } = [];

	public int Count => byName.Count;

	/// <summary>Every bone, followed by those on it.</summary>
	public IEnumerable<ModelBone> All => Roots.SelectMany( WithBelow );

	static IEnumerable<ModelBone> WithBelow( ModelBone bone ) => bone.Children.SelectMany( WithBelow ).Prepend( bone );

	public ModelBone Find( string name ) => string.IsNullOrEmpty( name ) ? null : byName.GetValueOrDefault( name );

	/// <summary>Adds the bones that are nodes of a document.</summary>
	public void Read( ModelDocument document )
	{
		foreach ( var node in document.In( "Skeleton", "Bone" ) )
		{
			var bone = Add( node.Name, node.Above( "Bone" )?.Name, new( node.Data.GetVector3( "origin" ), node.Data.GetAngles( "angles" ) ) );
			if ( bone is not null ) bone.IsKept = node.Data.GetBool( "do_not_discard", true );
		}
	}

	/// <summary>Adds one, unless there's one with its name. Returns it, or null.</summary>
	/// <param name="parent">Its parent's name. If there's none with that it has no parent.</param>
	public ModelBone Add( string name, string parent, in Transform local )
	{
		var bone = new ModelBone( name, local );
		if ( string.IsNullOrEmpty( name ) || !byName.TryAdd( name, bone ) ) return null;
		bone.Parent = Find( parent );
		SiblingsOf( bone ).Add( bone );
		return bone;
	}

	public ModelBones Copy()
	{
		var copy = new ModelBones();
		foreach ( var bone in All ) copy.Add( bone.Name, bone.Parent?.Name, bone.Local ).IsKept = bone.IsKept;
		return copy;
	}

	List<ModelBone> SiblingsOf( ModelBone bone ) => bone.Parent?.Children ?? Roots;

	/// <summary>Takes one out. Those on it stay where they are, on its parent.</summary>
	public void Remove( ModelBone bone )
	{
		var siblings = SiblingsOf( bone );
		var index = siblings.IndexOf( bone );
		siblings.RemoveAt( index );
		byName.Remove( bone.Name );
		foreach ( var child in bone.Children )
		{
			child.Local = bone.Local.ToWorld( child.Local );
			child.Parent = bone.Parent;
			siblings.Insert( index++, child );
		}
		bone.Children.Clear();
	}

	/// <summary>Gives one another name. False if that's taken.</summary>
	public bool Rename( ModelBone bone, string name )
	{
		if ( !bone.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) )
		{
			if ( !byName.TryAdd( name, bone ) ) return false;
			byName.Remove( bone.Name );
		}
		bone.Name = name;
		return true;
	}

	public void Resize( in ScaleAndMirror by )
	{
		foreach ( var root in Roots ) Resize( root, by, Transform.Zero, Transform.Zero );
	}

	static void Resize( ModelBone bone, in ScaleAndMirror by, in Transform oldParent, in Transform newParent )
	{
		var oldWorld = oldParent.ToWorld( bone.Local );
		var newWorld = by.Bone( oldWorld );
		bone.Local = newParent.ToLocal( newWorld );
		foreach ( var child in bone.Children ) Resize( child, by, oldWorld, newWorld );
	}

	public void Translate( Vector3 by )
	{
		foreach ( var root in Roots ) root.Local = root.Local with { Position = root.Local.Position + by };
	}

	/// <summary>
	/// What bones are called once left is right. One without another on the other side gets the name that would have.
	/// </summary>
	public Dictionary<string, string> SwappedSides()
	{
		var swapped = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var sided = All.Select( x => (x.Name, Side: SideOf( x.Name )) ).Where( x => x.Side is not null ).ToLookup( x => x.Side.Rest );
		foreach ( var pair in sided )
		{
			foreach ( var (name, side) in pair ) swapped.TryAdd( name, pair.LastOrDefault( x => x.Side.IsLeft != side.IsLeft ).Name ?? side.Other );
		}
		return swapped;
	}

	/// <param name="Rest">The name with a gap where its side is.</param>
	/// <param name="Other">The name for the other side.</param>
	sealed record Side( string Rest, bool IsLeft, string Other );

	static Side SideOf( string name )
	{
		foreach ( var comparison in (StringComparison[])[StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase] )
		{
			foreach ( var (left, right) in sides )
			{
				if ( Find( name, left, comparison ) is >= 0 and var atLeft ) return Split( atLeft, left, true, right );
				if ( Find( name, right, comparison ) is >= 0 and var atRight ) return Split( atRight, right, false, left );
			}
		}
		return null;

		Side Split( int at, string side, bool isLeft, string other ) =>
			new( $"{name[..at]}|{name[(at + side.Length)..]}", isLeft, name[..at] + other + name[(at + side.Length)..] );
	}

	/// <summary>Finds a side where it's the end of the name or of a word in it, or returns -1.</summary>
	static int Find( string name, string side, StringComparison comparison )
	{
		var at = name.IndexOf( side, comparison );
		while ( at >= 0 && at + side.Length < name.Length && name[at + side.Length] != '_' ) at = name.IndexOf( side, at + side.Length, comparison );
		return at;
	}

	/// <summary>Renames any number at once, so they can trade names.</summary>
	public void Rename( IReadOnlyDictionary<string, string> names )
	{
		var bones = All.ToList();
		byName.Clear();
		foreach ( var bone in bones )
		{
			var name = names.GetValueOrDefault( bone.Name, bone.Name );
			if ( byName.TryAdd( name, bone ) ) bone.Name = name;
			else byName.TryAdd( bone.Name, bone );
		}
	}
}
