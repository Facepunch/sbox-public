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

		CUtlVectorString chainIds = default;
		CUtlVectorString elementIds = default;
		CUtlVectorString bones = default;
		CUtlVectorString parentElements = default;
		try
		{
			chainIds = CUtlVectorString.Create( 4, 4 );
			elementIds = CUtlVectorString.Create( 4, 4 );
			bones = CUtlVectorString.Create( 4, 4 );
			parentElements = CUtlVectorString.Create( 4, 4 );
			NativeEngine.ModelDoc.GetSkeletonMapping( model.native, chainIds, elementIds, bones, parentElements );

			var chains = ReadStrings( chainIds );
			var elements = ReadStrings( elementIds );
			var boneNames = ReadStrings( bones );
			var parentIds = ReadStrings( parentElements );
			return elements.Select( ( element, index ) => new SkeletonMapElement( chains[index], element, boneNames[index], parentIds[index] ) ).ToList();
		}
		finally
		{
			if ( !parentElements.IsNull ) parentElements.DeleteThis();
			if ( !bones.IsNull ) bones.DeleteThis();
			if ( !elementIds.IsNull ) elementIds.DeleteThis();
			if ( !chainIds.IsNull ) chainIds.DeleteThis();
		}
	}
}
