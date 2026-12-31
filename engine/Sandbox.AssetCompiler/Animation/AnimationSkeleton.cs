namespace Sandbox.AssetCompiler.Animation;

/// <summary>The bones animation is made for, parents before their children.</summary>
sealed class AnimationSkeleton
{
	readonly Dictionary<string, int> indices = new( StringComparer.OrdinalIgnoreCase );

	/// <param name="parents">Each bone's parent, before it in the list, or -1.</param>
	/// <param name="pose">Where each one is relative to its parent when nothing animates it.</param>
	public AnimationSkeleton( IReadOnlyList<string> names, IReadOnlyList<int> parents, IReadOnlyList<BoneTransform> pose )
	{
		if ( parents.Count != names.Count || pose.Count != names.Count ) throw new ArgumentException( "A skeleton needs a parent and a transform for every bone" );
		for ( var i = 0; i < names.Count; i++ )
		{
			if ( parents[i] < -1 || parents[i] >= i ) throw new ArgumentException( $"The parent of bone \"{names[i]}\" isn't before it" );
			indices.TryAdd( names[i], i );
		}
		Names = [.. names];
		Parents = [.. parents];
		Pose = [.. pose];
	}

	public IReadOnlyList<string> Names { get; }

	public IReadOnlyList<int> Parents { get; }

	public IReadOnlyList<BoneTransform> Pose { get; }

	public int Count => Names.Count;

	/// <summary>A bone's index by its name in any case, or -1.</summary>
	public int Find( string name ) => name is not null && indices.TryGetValue( name, out var index ) ? index : -1;

	/// <summary>
	/// What a node of a model file is called as a bone: without its namespace, and with an underscore for anything but
	/// letters, digits, underscores and @.
	/// </summary>
	public static string CleanName( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return "";
		var colon = name.LastIndexOf( ':' );
		if ( colon >= 0 && colon < name.Length - 1 ) name = name[(colon + 1)..];

		// By the bytes of its UTF-8, as names in compiled files always have been
		return string.Concat( System.Text.Encoding.UTF8.GetBytes( name ).Select( x => char.IsAsciiLetterOrDigit( (char)x ) || x is (byte)'_' or (byte)'@' ? (char)x : '_' ) );
	}
}

/// <summary>Values animated along with the bones: morph targets, and curves the artist made.</summary>
/// <param name="Id">What the set is called.</param>
sealed record FloatChannelSet( string Id, IReadOnlyList<string> Channels );
