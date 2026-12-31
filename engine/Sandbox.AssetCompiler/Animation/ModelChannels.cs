namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// Everything a model's animations can animate, in channels: where its bones are, how they're turned, its morphs, and how
/// big its bones are. Every value in a channel has a number that's its own in the whole model.
/// </summary>
sealed class ModelChannels
{
	readonly AnimationSkeleton skeleton;
	readonly IReadOnlyList<string> morphs;
	readonly Channel positions, rotations, scales;
	readonly Channel morphValues;

	sealed record Channel( int Index, string Class, string Variable, int Type, IReadOnlyList<string> Names, int[] Ids )
	{
		/// <summary>Which 32nd of the channel each value is in, for the engine to skip the parts it doesn't want.</summary>
		public uint[] Masks { get; } = [.. Enumerable.Range( 0, Names.Count ).Select( x => 1u << (int)(32L * x / Names.Count) )];

		public Kv3Value ToKv3() => new Kv3ObjectValue
		{
			{ "m_szChannelClass", Class },
			{ "m_szVariableName", Variable },
			{ "m_nFlags", 0 },
			{ "m_nType", Type },
			{ "m_szGrouping", "" },
			{ "m_szDescription", "" },
			{ "m_szElementNameArray", Kv3Format.List( Names, x => x ) },
			{ "m_nElementIndexArray", Kv3Format.List( Ids, x => x ) },
			{ "m_nElementMaskArray", Kv3Format.List( Masks, x => (long)x ) },
		};
	}

	public ModelChannels( AnimationSkeleton skeleton, IReadOnlyList<string> morphs )
	{
		this.skeleton = skeleton;
		this.morphs = morphs;
		var bones = skeleton.Count;
		if ( bones * 3L + morphs.Count > ushort.MaxValue ) throw new CompileException( $"The model has too much to animate: {bones} bones and {morphs.Count} morphs" );

		var next = 0;
		positions = new( next++, "BoneChannel", "Position", 3, skeleton.Names, [.. Enumerable.Range( 0, bones ).Select( x => x * 2 )] );
		rotations = new( next++, "BoneChannel", "Angle", 4, skeleton.Names, [.. Enumerable.Range( 0, bones ).Select( x => x * 2 + 1 )] );
		if ( morphs.Count > 0 ) morphValues = new( next++, "MorphChannel", "data", 1, morphs, [.. Enumerable.Range( bones * 2, morphs.Count )] );
		scales = new( next, "BoneChannel", "Scale", 1, skeleton.Names, [.. Enumerable.Range( bones * 2 + morphs.Count, bones )] );
	}

	/// <summary>Packs a range of frames.</summary>
	public List<AnimationSegment> Pack( AnimationTracks tracks, int start, int count, bool exact, bool scale )
	{
		var segments = new List<AnimationSegment>();
		SegmentPacking.Positions( segments, positions.Index, positions.Ids, positions.Masks, tracks.Bones, start, count );
		SegmentPacking.Rotations( segments, rotations.Index, rotations.Ids, rotations.Masks, tracks.Bones, start, count, exact );
		if ( morphValues is not null ) SegmentPacking.Floats( segments, morphValues.Index, morphValues.Ids, morphValues.Masks, tracks.Channels, start, count );
		if ( scale )
		{
			var sizes = Array.ConvertAll( tracks.Bones, x => Array.ConvertAll( x[start..(start + count)], y => y.Scale ) );
			SegmentPacking.Floats( segments, scales.Index, scales.Ids, scales.Masks, sizes, 0, count );
		}
		return segments;
	}

	/// <summary>What the engine finds values in animations by, and the pose of bones they don't have.</summary>
	public Kv3Value ToKv3()
	{
		var bones = new Kv3ArrayValue();
		for ( var i = 0; i < skeleton.Count; i++ )
		{
			var pose = skeleton.Pose[i].Tidy();
			bones.Add( new Kv3ObjectValue
			{
				{ "m_name", skeleton.Names[i] },
				{ "m_parent", skeleton.Parents[i] },
				{ "m_pos", Kv3Format.Vector( pose.Position ) },
				{ "m_quat", Kv3Format.Quaternion( pose.Rotation ) },
				{ "m_qAlignment", Kv3Format.Vector( default( Vector4 ) ) },

				// Is animated
				{ "m_flags", 64 },
			} );
		}

		var all = new[] { positions, rotations, morphValues, scales }.Where( x => x is not null ).ToArray();
		return new Kv3ObjectValue
		{
			{ "m_name", "" },
			{ "m_boneArray", bones },
			{ "m_userArray", new Kv3ArrayValue() },
			{ "m_morphArray", new Kv3ArrayValue() },
			{ "m_nChannelElements", all.Sum( x => x.Ids.Length ) },
			{ "m_dataChannelArray", Kv3Format.List( all, x => x.ToKv3() ) },
		};
	}
}
