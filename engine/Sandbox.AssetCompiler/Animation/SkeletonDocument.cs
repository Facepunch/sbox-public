using Borealis.Source2.Resources;
using Sandbox.AssetCompiler.Resources;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// A .skel: the bones of one or more model files under a single root, which clips and graphs are made for.
/// </summary>
sealed class SkeletonDocument
{
	public AnimationSkeleton Skeleton { get; private init; }

	/// <summary>The first bone isn't in the source. It holds the source's several roots together, and never moves.</summary>
	public bool SyntheticRoot { get; private init; }

	/// <summary>How many bones, from the first, are animated from far away.</summary>
	public int LowDetailBones { get; private init; }

	/// <summary>What the source was scaled by, and so what clips for it are.</summary>
	public float Scale { get; private init; }

	public IReadOnlyList<FloatChannelSet> Channels { get; private init; }

	/// <summary>Imports the bones a skeleton's source names.</summary>
	/// <param name="name">What messages call it.</param>
	public static SkeletonDocument Import( CompileContext context, Kv3Value document, string name )
	{
		var source = document.GetString( "m_sourceFilename" );
		if ( source.Length == 0 ) throw new CompileException( $"{name} doesn't say what file its bones are in (m_sourceFilename)" );
		var more = document.GetArray( "m_additionalSourceFilenames" ).Select( x => x.AsString() ).ToArray();
		if ( more.Contains( "" ) ) throw new CompileException( $"{name} has an empty name in m_additionalSourceFilenames" );

		var scale = document.GetFloat( "m_flGlobalScale", 1 );
		if ( !float.IsFinite( scale ) ) throw new CompileException( $"{name} has a scale that isn't a number" );

		var tree = new SourceBones();
		foreach ( var file in more.Prepend( source ) ) tree.Add( context, SourceFile.Load( context, file ), file, scale );
		var bones = tree.InOrder();
		if ( bones.Count == 0 ) throw new CompileException( $"{source} has no bones" );

		var (names, parents, pose, synthetic) = PickRoot( context, bones, document.GetString( "m_rootBoneName" ), source, name );
		var low = MoveHighDetailBonesLast( context, document.GetArray( "m_highLODBones" ), names, parents, pose, name );
		var skeleton = new AnimationSkeleton( names, parents, pose );
		return new() { Skeleton = skeleton, SyntheticRoot = synthetic, LowDetailBones = low, Scale = scale, Channels = ReadChannels( context, document, skeleton, name ) };
	}

	/// <summary>
	/// Graphs need one root. A source often has several, for the targets hands reach for and props, so those go under one
	/// that's made up, unless the document picks one to use only what's under it.
	/// </summary>
	static (List<string> Names, List<int> Parents, List<BoneTransform> Pose, bool Synthetic) PickRoot( CompileContext context, List<SourceBone> bones, string rootName, string source, string name )
	{
		var roots = bones.Where( x => x.Parent is null ).ToArray();
		SourceBone root = null;
		if ( rootName.Length > 0 )
		{
			root = bones.Find( x => x.Name.Equals( rootName, StringComparison.OrdinalIgnoreCase ) )
				?? throw new CompileException( $"{name} has \"{rootName}\" as its root bone, which isn't in {source}. The roots there are {List( roots )}" );
		}
		else if ( roots.Length == 1 ) root = roots[0];

		var kept = new HashSet<SourceBone>();
		foreach ( var bone in bones )
		{
			if ( root is null || bone == root || (bone.Parent is not null && kept.Contains( bone.Parent )) ) kept.Add( bone );
		}
		if ( kept.Count < bones.Count )
		{
			context.Warning( $"{name} has {kept.Count} of the {bones.Count} bones in its source. These aren't under \"{root.Name}\", so nothing can pose them: {List( bones.Where( x => !kept.Contains( x ) ) )}" );
		}

		var synthetic = root is null;
		var names = new List<string>();
		var parents = new List<int>();
		var pose = new List<BoneTransform>();
		if ( synthetic )
		{
			var made = "root";
			for ( var i = 1; bones.Exists( x => x.Name.Equals( made, StringComparison.OrdinalIgnoreCase ) ); i++ ) made = $"root_{i}";
			names.Add( made );
			parents.Add( -1 );
			pose.Add( BoneTransform.Identity );
		}

		var indices = new Dictionary<SourceBone, int>();
		foreach ( var bone in bones.Where( kept.Contains ) )
		{
			indices[bone] = names.Count;
			names.Add( bone.Name );
			parents.Add( bone.Parent is not null && indices.TryGetValue( bone.Parent, out var parent ) ? parent : synthetic ? 0 : -1 );
			pose.Add( bone.Local );
		}
		return (names, parents, pose, synthetic);
	}

	static string List( IEnumerable<SourceBone> bones )
	{
		var names = bones.Select( x => x.Name ).ToArray();
		return string.Join( ", ", names.Take( 8 ) ) + (names.Length > 8 ? $" and {names.Length - 8} more" : "");
	}

	/// <summary>
	/// From far away only the first bones are animated, so the ones only needed up close go last, with everything under them.
	/// Returns how many are before those.
	/// </summary>
	static int MoveHighDetailBonesLast( CompileContext context, IReadOnlyList<Kv3Value> named, List<string> names, List<int> parents, List<BoneTransform> pose, string name )
	{
		var high = new bool[names.Count];
		foreach ( var bone in named.Select( x => x.AsString() ) )
		{
			var index = names.FindIndex( x => x.Equals( bone, StringComparison.OrdinalIgnoreCase ) );
			if ( index < 0 ) context.Warning( $"{name} has a bone in m_highLODBones that isn't in its source: \"{bone}\"" );
			else high[index] = true;
		}
		for ( var i = 0; i < high.Length; i++ ) high[i] |= parents[i] >= 0 && high[parents[i]];

		var order = Enumerable.Range( 0, high.Length ).OrderBy( x => high[x] ).ToArray();
		var moved = new int[order.Length];
		for ( var i = 0; i < order.Length; i++ ) moved[order[i]] = i;

		var (oldNames, oldParents, oldPose) = (names.ToArray(), parents.ToArray(), pose.ToArray());
		for ( var i = 0; i < order.Length; i++ )
		{
			names[i] = oldNames[order[i]];
			parents[i] = oldParents[order[i]] is >= 0 and var parent ? moved[parent] : -1;
			pose[i] = oldPose[order[i]];
		}
		return high.Count( x => !x );
	}

	static List<FloatChannelSet> ReadChannels( CompileContext context, Kv3Value document, AnimationSkeleton skeleton, string name )
	{
		var sets = new List<FloatChannelSet>();
		foreach ( var set in document.GetArray( "m_floatChannelSets" ) )
		{
			var id = set.GetString( "m_ID" );
			if ( id.Length == 0 ) throw new CompileException( $"{name} has a set of float channels with no m_ID" );

			var channels = new List<string>();
			foreach ( var channel in set.GetArray( "m_channelIDs" ).Select( x => x.AsString() ) )
			{
				if ( channel.Length == 0 ) throw new CompileException( $"{name} has a float channel with no name in \"{id}\"" );
				if ( skeleton.Find( channel ) >= 0 ) throw new CompileException( $"{name} has a float channel in \"{id}\" called \"{channel}\", which is a bone" );
				if ( channels.Contains( channel, StringComparer.OrdinalIgnoreCase ) ) context.Warning( $"{name} has the float channel \"{channel}\" in \"{id}\" more than once" );
				else channels.Add( channel );
			}
			if ( channels.Count == 0 ) throw new CompileException( $"{name} has a set of float channels, \"{id}\", with nothing in it" );
			sets.Add( new( id, channels ) );
		}
		return sets;
	}

	/// <summary>
	/// The skeleton another asset is made for: from its source, or its compiled file when it was published without the
	/// source, or without the model file that has its bones.
	/// </summary>
	public static SkeletonDocument Load( CompileContext context, string path )
	{
		if ( context.Resolve( path ) is null )
		{
			context.ReadInput( path, optional: true );
			return LoadCompiled( context, path, 1 );
		}

		var document = Kv3TextSerializer.Parse( context.ReadInputText( path ) ).Root;
		var source = document.GetString( "m_sourceFilename" );
		if ( source.Length > 0 && context.Resolve( source ) is null )
		{
			context.ReadInput( source, optional: true );
			return LoadCompiled( context, path, document.GetFloat( "m_flGlobalScale", 1 ) );
		}
		return Import( context, document, path );
	}

	static SkeletonDocument LoadCompiled( CompileContext context, string path, float scale )
	{
		var file = context.ReadCompiled( path ) ?? throw new CompileException( $"Can't find the skeleton {path}" );
		if ( Kv3.Read( file.Block( "DATA" ).ToArray() ) is not Dictionary<string, object> data ) throw new CompileException( $"{path}_c isn't a skeleton" );

		var names = Items( data, "m_boneIDs" ).Select( x => x as string ).ToArray();
		var parents = Items( data, "m_parentIndices" ).Select( x => (int)Number( x ) ).ToArray();
		var pose = Items( data, "m_parentSpaceReferencePose" ).Select( x => (x as object[] ?? []).Select( Number ).ToArray() ).ToArray();
		if ( names.Length == 0 || parents.Length != names.Length || pose.Length != names.Length ) throw new CompileException( $"{path}_c has no bones, or doesn't have a parent and transform for each" );
		for ( var i = 0; i < names.Length; i++ )
		{
			if ( string.IsNullOrEmpty( names[i] ) || parents[i] >= i || parents[i] < (i == 0 ? -1 : 0) ) throw new CompileException( $"Bone {i} of {path}_c has no name, or a parent that isn't before it" );
			if ( pose[i].Length != 8 || !pose[i].All( float.IsFinite ) || pose[i][3] != 1 ) throw new CompileException( $"Bone \"{names[i]}\" of {path}_c has a transform that can't be used" );
		}

		var low = data.TryGetValue( "m_numBonesToSampleAtLowLOD", out var count ) ? (int)Number( count ) : names.Length;
		if ( low < 0 || low > names.Length ) throw new CompileException( $"{path}_c has {names.Length} bones, but animates {low} of them from far away" );

		return new()
		{
			Skeleton = new( names, parents, [.. pose.Select( x => new BoneTransform( new( x[0], x[1], x[2] ), new( x[4], x[5], x[6], x[7] ) ) )] ),
			SyntheticRoot = data.GetValueOrDefault( "m_bSyntheticRootBone" ) is true,
			LowDetailBones = low,
			Scale = data.TryGetValue( "m_flGlobalScale", out var known ) ? Number( known ) : scale,
			Channels = [.. Items( data, "m_floatChannelSets" ).OfType<Dictionary<string, object>>().Select( x => new FloatChannelSet( x.GetValueOrDefault( "m_ID" ) as string ?? "", [.. Items( x, "m_channelIDs" ).OfType<string>()] ) )],
		};
	}

	static object[] Items( Dictionary<string, object> data, string name ) => data.GetValueOrDefault( name ) as object[] ?? [];

	static float Number( object value ) => value is IConvertible and not string ? Convert.ToSingle( value, System.Globalization.CultureInfo.InvariantCulture ) : float.NaN;
}

/// <summary>A bone of the source, and what's under it.</summary>
sealed class SourceBone
{
	public string Name { get; init; }

	public SourceBone Parent { get; init; }

	public BoneTransform Local { get; init; }

	public List<SourceBone> Children { get; } = [];
}

/// <summary>The bones of several model files as one hierarchy, joined where they have the same name.</summary>
sealed class SourceBones
{
	readonly List<SourceBone> roots = [];
	readonly Dictionary<string, SourceBone> byName = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Adds what a file has that the ones before it don't.</summary>
	public void Add( CompileContext context, SourceScene scene, string file, float scale )
	{
		var names = new string[scene.Nodes.Count];
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < scene.Nodes.Count; i++ )
		{
			var node = scene.Nodes[i];
			if ( !node.IsJoint ) continue;

			var name = AnimationSkeleton.CleanName( node.Name );
			if ( used.Contains( name ) )
			{
				var renamed = $"{name}_duplicate";
				for ( var n = 1; used.Contains( renamed ); n++ ) renamed = $"{name}_duplicate{n}";
				context.Warning( $"{file} has more than one bone called \"{name}\". One is \"{renamed}\" now" );
				name = renamed;
			}
			used.Add( name );
			names[i] = name;
		}

		for ( var i = 0; i < scene.Nodes.Count; i++ )
		{
			if ( names[i] is null || byName.ContainsKey( names[i] ) ) continue;

			// Bones can be under nodes that aren't any, which still move them
			var local = BoneTransform.From( scene.Nodes[i].Local, scale );
			var parent = scene.Nodes[i].Parent;
			for ( ; parent >= 0 && names[parent] is null; parent = scene.Nodes[parent].Parent ) local = BoneTransform.From( scene.Nodes[parent].Local, scale ) * local;

			var under = parent >= 0 ? byName[names[parent]] : null;
			var bone = new SourceBone { Name = names[i], Parent = under, Local = local };
			(under?.Children ?? roots).Add( bone );
			byName.Add( bone.Name, bone );
		}
	}

	/// <summary>Each bone followed by everything under it.</summary>
	public List<SourceBone> InOrder()
	{
		var order = new List<SourceBone>();
		var next = new Stack<SourceBone>( Enumerable.Reverse( roots ) );
		while ( next.TryPop( out var bone ) )
		{
			order.Add( bone );
			foreach ( var child in Enumerable.Reverse( bone.Children ) ) next.Push( child );
		}
		return order;
	}
}
