using NativeEngine;
using System.Text;

namespace Sandbox;

public sealed partial class ModelBuilder
{
	private void ApplyMorphTargets()
	{
		foreach ( var mesh in meshes )
		{
			if ( mesh?.MorphTargets is { Count: > 0 } )
				SetMorphTargets( mesh );
		}
	}

	private static unsafe void SetMorphTargets( Mesh mesh )
	{
		IReadOnlyDictionary<string, MorphDelta[]> targets;
		lock ( mesh.Buffers )
		{
			mesh.Buffers.MorphsPublished = true;
			targets = mesh.MorphTargets;
		}

		if ( targets is not { Count: > 0 } ) return;

		if ( !Mesh.TryGetMorphAtlasSize( mesh.VertexCount, targets.Count, out _, out _ ) )
		{
			Log.Warning( $"Skipping {targets.Count} morph targets on a mesh with {mesh.VertexCount} vertices, they exceed the maximum morph texture size" );
			return;
		}

		long totalDeltas = 0;
		foreach ( var deltas in targets.Values )
			totalDeltas += deltas.Length;

		if ( totalDeltas > Mesh.MaxMorphDeltas )
		{
			Log.Warning( $"Skipping morph targets with {totalDeltas} deltas, the maximum is {Mesh.MaxMorphDeltas}" );
			return;
		}

		// The deltas stay with the mesh (Mesh.MorphTargets); Source 2's morph set gets each morph's name and where its
		// deltas are, for its flex controllers and rules
		var morphNameBuilder = new StringBuilder();
		var morphDescs = new Mesh.MorphNativeDesc[targets.Count];

		var byteOffset = 0;
		var index = 0;
		var startDelta = 0;
		foreach ( var (name, deltas) in targets )
		{
			var byteLength = Encoding.UTF8.GetByteCount( name );

			morphDescs[index++] = new Mesh.MorphNativeDesc
			{
				NameOffset = byteOffset,
				NameLength = byteLength,
				StartDelta = startDelta,
				NumDeltas = deltas.Length
			};

			morphNameBuilder.Append( name );
			byteOffset += byteLength;
			startDelta += deltas.Length;
		}

		fixed ( Mesh.MorphNativeDesc* morphDescPointer = morphDescs )
		{
			MeshGlue.SetMeshMorphData(
				mesh.native,
				mesh.VertexCount,
				(IntPtr)morphDescPointer, targets.Count,
				morphNameBuilder.ToString() );
		}
	}
}
