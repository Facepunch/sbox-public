using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Sources;

/// <summary>Makes a skin from what moves each vertex, one vertex after another.</summary>
sealed class SkinBuilder
{
	/// <summary>How far from 1 the weights of a vertex can be without being scaled.</summary>
	const float Tolerance = 1e-4f;

	readonly List<int> joints = [];
	readonly Dictionary<int, int> numbers = [];
	readonly List<int> starts = [0];
	readonly List<(int Joint, float Weight)> influences = [];

	/// <summary>Adds to what moves the vertex. Files can have the same joint more than once, which counts together.</summary>
	public void Add( int node, float weight )
	{
		if ( !numbers.TryGetValue( node, out var joint ) )
		{
			numbers[node] = joint = joints.Count;
			joints.Add( node );
		}

		var start = starts[^1];
		var own = CollectionsMarshal.AsSpan( influences )[start..];
		for ( var i = 0; i < own.Length; i++ )
		{
			if ( own[i].Joint != joint ) continue;
			own[i].Weight += weight;
			return;
		}
		influences.Add( (joint, weight) );
	}

	public void EndVertex()
	{
		var own = CollectionsMarshal.AsSpan( influences )[starts[^1]..];
		var total = 0f;
		for ( var i = 0; i < own.Length; i++ )
		{
			// Lightest first, and otherwise in the file's order
			var influence = own[i];
			total += influence.Weight;
			var at = i;
			for ( ; at > 0 && own[at - 1].Weight > influence.Weight; at-- ) own[at] = own[at - 1];
			own[at] = influence;
		}
		if ( total >= Tolerance && Math.Abs( total - 1 ) > Tolerance )
		{
			foreach ( ref var influence in own ) influence.Weight /= total;
		}
		starts.Add( influences.Count );
	}

	/// <summary>Null when nothing moves any vertex.</summary>
	public SourceSkin ToSkin() => influences.Count == 0 ? null : new() { Joints = [.. joints], Starts = [.. starts], Influences = [.. influences] };
}
