using System.IO;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.ModelTools;

namespace Editor;

public static partial class EditorUtility
{
	public record struct SkeletonMapElement( string ChainId, string ElementId, string BoneName, string ParentElementId );

	// Humanoid (biped) mapping, flattened in chain order.
	public static IReadOnlyList<SkeletonMapElement> GetSkeletonMapping( Model model )
	{
		if ( model is null || model.IsError || model.BoneCount == 0 )
			return [];

		if ( AssetCompilers.Mounts.Find( SkeletonMapping.TypesPath ) is not { } file )
		{
			Log.Warning( $"Can't map the skeleton of {model.Name}: {SkeletonMapping.TypesPath} isn't there" );
			return [];
		}

		var types = Kv3TextSerializer.Parse( File.ReadAllText( file.FullPath ) ).Root;
		var bones = Enumerable.Range( 0, model.BoneCount ).Select( model.GetBoneName ).ToArray();
		return SkeletonMapping.Map( types, "biped", bones ).ConvertAll( x => new SkeletonMapElement( x.Chain, x.Element, x.Bone, x.ParentElement ) );
	}
}
