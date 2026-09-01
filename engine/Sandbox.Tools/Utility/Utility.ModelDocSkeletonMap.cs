using NativeEngine;

namespace Editor;

public static partial class EditorUtility
{
	public record struct SkeletonMapElement( string ChainId, string ElementId, string BoneName, string ParentElementId );

	// Humanoid (biped) mapping, flattened in chain order.
	public static IReadOnlyList<SkeletonMapElement> GetSkeletonMapping( Model model )
	{
		if ( model is null || model.IsError || model.BoneCount == 0 || !EnsureModelDocService() )
			return [];

		var names = new List<string>();
		var parents = new List<string>();

		for ( var index = 0; index < model.BoneCount; index++ )
		{
			names.Add( model.GetBoneName( index ) );
			parents.Add( model.GetBoneParent( index ).ToString() );
		}

		var chainIds = CUtlVectorString.Create( 4, 4 );
		var elementIds = CUtlVectorString.Create( 4, 4 );
		var bones = CUtlVectorString.Create( 4, 4 );
		var parentElements = CUtlVectorString.Create( 4, 4 );
		NativeEngine.ModelDoc.GetSkeletonMapping( string.Join( ';', names ), string.Join( ';', parents ), chainIds, elementIds, bones, parentElements );

		var chains = TakeStrings( chainIds );
		var elements = TakeStrings( elementIds );
		var boneNames = TakeStrings( bones );
		var parentIds = TakeStrings( parentElements );
		return elements.Select( ( element, index ) => new SkeletonMapElement( chains[index], element, boneNames[index], parentIds[index] ) ).ToList();
	}
}
