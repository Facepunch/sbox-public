namespace Editor.AnimGraph;

/// <summary>
/// Turns the sparse weights a mask is authored with into a weight for every bone, the same way
/// the animation system does when it builds the mask - so what's drawn on the model is what the
/// graph will actually blend through.
/// </summary>
internal sealed class BoneMaskWeights
{
	private const float Unset = -1f;

	public static (string Name, int ParentIndex)[] GetBones( Model model )
		=> model?.Bones.AllBones.Select( bone => (bone.Name, bone.Parent?.Index ?? -1) ).ToArray() ?? [];

	public static (string Name, int ParentIndex)[] GetBones( Skeleton skeleton )
		=> skeleton?.Bones.Select( bone => (bone.Name, bone.ParentIndex) ).ToArray() ?? [];

	private readonly Dictionary<string, int> _indices = new( StringComparer.OrdinalIgnoreCase );
	private readonly float[] _authored, _weights;
	private readonly List<int> _chain = new();
	public (string Name, int ParentIndex)[] Bones { get; }
	public Dictionary<string, float> Values { get; } = new( StringComparer.OrdinalIgnoreCase );

	public BoneMaskWeights( Skeleton skeleton )
	{
		Bones = GetBones( skeleton );
		_authored = new float[Bones.Length];
		_weights = new float[Bones.Length];
		for ( int i = 0; i < Bones.Length; ++i )
			_indices[Bones[i].Name] = i;
	}

	// Reuse the hierarchy and work buffers for the whole slider drag.
	public void Update( SkeletonDocument.BoneMask mask )
	{
		var bones = Bones;
		var count = bones.Length;
		var authored = _authored;
		var weights = _weights;
		var chain = _chain;
		Array.Fill( authored, Unset );
		if ( mask != null )
		{
			foreach ( var weight in mask.Weights )
				if ( weight.Bone != null && _indices.TryGetValue( weight.Bone, out var index ) )
					authored[index] = weight.Weight.Clamp( 0f, 1f );
		}
		authored.CopyTo( weights, 0 );

		for ( var i = count - 1; i > 0; i-- )
		{
			var parent = ParentOf( bones, i );

			if ( weights[i] == Unset )
				FillChain( bones, authored, weights, chain, i, parent );
			else if ( parent >= 0 && weights[parent] == Unset )
				FeatherChain( bones, authored, weights, chain, i, parent );
		}

		for ( var i = 0; i < count; i++ )
		{
			Values[bones[i].Name] = weights[i] == Unset ? 0f : weights[i];
		}

	}

	/// <summary>
	/// An unweighted bone takes the first weight above it, and the whole chain up to that bone
	/// takes it with them. A chain that reaches a root without finding one is left at zero.
	/// </summary>
	private static void FillChain( IReadOnlyList<(string Name, int ParentIndex)> bones, float[] authored, float[] weights, List<int> chain, int index, int parent )
	{
		chain.Clear();
		chain.Add( index );

		var weight = 0f;

		while ( parent >= 0 )
		{
			if ( authored[parent] != Unset )
			{
				weight = authored[parent];
				break;
			}

			chain.Add( parent );
			parent = ParentOf( bones, parent );
		}

		// A root is nobody's chain to set - it's left alone here and zeroed at the end
		if ( parent < 0 )
			chain.RemoveAt( chain.Count - 1 );

		foreach ( var bone in chain )
		{
			weights[bone] = weight;
		}
	}

	/// <summary>
	/// A weighted bone hanging off unweighted parents ramps up to it, so the mask fades in over
	/// the bones between it and the next weight above.
	/// </summary>
	private static void FeatherChain( IReadOnlyList<(string Name, int ParentIndex)> bones, float[] authored, float[] weights, List<int> chain, int index, int parent )
	{
		var end = weights[index];
		var start = Unset;

		chain.Clear();
		chain.Add( index );

		while ( parent >= 0 )
		{
			chain.Add( parent );

			if ( authored[parent] != Unset )
			{
				start = authored[parent];
				break;
			}

			parent = ParentOf( bones, parent );
		}

		for ( var i = chain.Count - 2; i > 0; i-- )
		{
			var through = (float)i / (chain.Count - 1);

			weights[chain[i]] = start == Unset ? 0f : end + (start - end) * through;
		}
	}

	private static int ParentOf( IReadOnlyList<(string Name, int ParentIndex)> bones, int index ) => bones[index].ParentIndex;
}
