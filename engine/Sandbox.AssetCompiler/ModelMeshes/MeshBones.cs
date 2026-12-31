using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>Turns the joints of a model file into bones, and skins into ones on other bones.</summary>
static class MeshBones
{
	/// <summary>A file's joints, each on the nearest one above it.</summary>
	/// <param name="numbers">The bone each node of the scene is, or the one it moves with, or -1.</param>
	public static List<MeshBone> Of( SourceScene scene, out int[] numbers )
	{
		var bones = new List<MeshBone>();
		numbers = new int[scene.Nodes.Count];
		var world = new Transform[numbers.Length];
		for ( var i = 0; i < numbers.Length; i++ )
		{
			var node = scene.Nodes[i];
			world[i] = node.Parent < 0 ? node.Local : world[node.Parent].ToWorld( node.Local );
			numbers[i] = node.Parent < 0 ? -1 : numbers[node.Parent];
			if ( !node.IsJoint ) continue;
			bones.Add( new( node.Name, numbers[i], world[i] ) );
			numbers[i] = bones.Count - 1;
		}
		return bones;
	}

	/// <summary>
	/// A skin on other bones. Where several of a vertex's become the same one it has their weights together.
	/// </summary>
	/// <param name="numbers">What each number its joints have now becomes, or -1 when nothing is on it.</param>
	/// <param name="count">How many bones there are. If there are none it's not a skin anymore.</param>
	public static SourceSkin Renumber( SourceSkin skin, int[] numbers, int count )
	{
		if ( skin is null || count == 0 ) return null;

		var influences = new List<(int Joint, float Weight)>( skin.Influences.Length );
		var starts = new int[skin.Starts.Length];
		for ( var vertex = 0; vertex + 1 < starts.Length; vertex++ )
		{
			var first = influences.Count;
			foreach ( var (joint, weight) in skin.Influences.AsSpan( skin.Starts[vertex]..skin.Starts[vertex + 1] ) )
			{
				var number = numbers[skin.Joints[joint]];
				if ( number < 0 ) continue;
				var known = influences.FindIndex( first, x => x.Joint == number );
				if ( known < 0 ) influences.Add( (number, weight) );
				else influences[known] = (number, influences[known].Weight + weight);
			}

			// Lightest first, which adding them up can have changed
			for ( var i = first + 1; i < influences.Count; i++ )
			{
				for ( var k = i; k > first && influences[k].Weight < influences[k - 1].Weight; k-- ) (influences[k], influences[k - 1]) = (influences[k - 1], influences[k]);
			}
			starts[vertex + 1] = influences.Count;
		}
		return new() { Joints = [.. Enumerable.Range( 0, count )], Starts = starts, Influences = [.. influences] };
	}
}
