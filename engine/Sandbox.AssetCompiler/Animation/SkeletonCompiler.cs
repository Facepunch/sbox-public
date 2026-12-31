using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>Compiles .skel: bones, masks that weight them, and names of values animated with them.</summary>
sealed class SkeletonCompiler : TypeCompiler
{
	public override string Identifier => "CompileAnimSkeleton";

	public override string Extension => "skel";

	public override IReadOnlyList<(string Name, uint Version)> Versions { get; } = [("Animation Skeleton Compiler Version", 7)];

	public override void Compile( CompileContext context )
	{
		if ( context.Describing ) return;

		var document = Kv3TextSerializer.Parse( context.ReadSourceText() ).Root;
		var made = SkeletonDocument.Import( context, document, context.ResourceName );
		var skeleton = made.Skeleton;
		context.WriteData( new Kv3ObjectValue
		{
			{ "m_boneIDs", Kv3Format.List( skeleton.Names, x => x ) },
			{ "m_parentIndices", Kv3Format.List( skeleton.Parents, x => x ) },
			{ "m_parentSpaceReferencePose", Kv3Format.List( skeleton.Pose, x => x.ToKv3() ) },
			{ "m_maskDefinitions", Kv3Format.List( document.GetArray( "m_boneMaskSetDefinitions" ), x => Mask( context, x ) ) },
			{ "m_floatChannelSets", Kv3Format.List( made.Channels, x => new Kv3ObjectValue { { "m_ID", x.Id }, { "m_channelIDs", Kv3Format.List( x.Channels, y => y ) } } ) },
			{ "m_numBonesToSampleAtLowLOD", made.LowDetailBones },
			{ "m_bIsPropSkeleton", document.GetBool( "m_bIsAttachableProp" ) },
			{ "m_bSyntheticRootBone", made.SyntheticRoot },
			{ "m_flGlobalScale", made.Scale },
		} );
	}

	/// <summary>Only has the bones that were given a weight. The engine works out the ones between and under them.</summary>
	static Kv3Value Mask( CompileContext context, Kv3Value mask )
	{
		var id = mask.GetString( "m_ID" );
		if ( id.Length == 0 ) throw new CompileException( "A bone mask has no m_ID" );

		var list = mask.Get( "m_primaryWeightList" );
		var bones = list.GetArray( "m_boneIDs" ).Select( x => x.AsString() ).ToArray();
		var weights = list.GetArray( "m_weights" ).Select( x => (float)x.AsDouble() ).ToArray();
		if ( bones.Length == 0 ) throw new CompileException( $"The bone mask \"{id}\" has no bones" );
		if ( weights.Length != bones.Length ) throw new CompileException( $"The bone mask \"{id}\" has {bones.Length} bones and {weights.Length} weights" );
		if ( bones.Contains( "" ) ) throw new CompileException( $"The bone mask \"{id}\" has a weight for a bone with no name" );

		var channels = list.GetFloat( "m_defaultFloatChannelWeight", 1 );
		if ( !(channels >= 0 && channels <= 1) ) throw new CompileException( $"The bone mask \"{id}\" has a float channel weight of {channels}, which isn't from 0 to 1" );

		return new Kv3ObjectValue
		{
			{ "m_ID", id },
			{ "m_primaryWeightList", new Kv3ObjectValue
			{
				{ "m_skeletonName", ResourceReference.Read( context, context.ResourceName ).ToKv3() },
				{ "m_defaultFloatChannelWeight", channels },
				{ "m_boneIDs", Kv3Format.List( bones, x => x ) },
				{ "m_weights", Kv3Format.List( weights, x => x ) },
			} },
			{ "m_secondaryWeightLists", new Kv3ArrayValue() },
		};
	}
}
