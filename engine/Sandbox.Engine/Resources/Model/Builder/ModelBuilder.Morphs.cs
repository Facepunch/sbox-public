using NativeEngine;
using System.Text;

namespace Sandbox;

public sealed partial class ModelBuilder
{
	private void ApplyMorphTargets()
	{
		foreach ( var mesh in meshes )
		{
			if ( mesh?.Buffers.CompiledMorphs is { Controllers.Count: > 0 } authored )
				SetMorphNames( mesh, authored.Controllers.Count, authored.Controllers.Select( c => (c.Name, 0) ) );
			else if ( mesh?.MorphTargets is { Count: > 0 } )
				SetMorphTargets( mesh );
		}
	}

	private static void SetMorphTargets( Mesh mesh )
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

		SetMorphNames( mesh, targets.Count, targets.Select( t => (t.Key, t.Value.Length) ) );
	}

	// Animation addresses controllers by their native model indices. The render mesh retains the authored rules and atlas.
	private static unsafe void SetMorphNames( Mesh mesh, int count, IEnumerable<(string Name, int DeltaCount)> targets )
	{
		var morphNameBuilder = new StringBuilder();
		var morphDescs = new Mesh.MorphNativeDesc[count];

		var byteOffset = 0;
		var index = 0;
		var startDelta = 0;
		foreach ( var (name, deltaCount) in targets )
		{
			var byteLength = Encoding.UTF8.GetByteCount( name );

			morphDescs[index++] = new Mesh.MorphNativeDesc
			{
				NameOffset = byteOffset,
				NameLength = byteLength,
				StartDelta = startDelta,
				NumDeltas = deltaCount
			};

			morphNameBuilder.Append( name );
			byteOffset += byteLength;
			startDelta += deltaCount;
		}

		fixed ( Mesh.MorphNativeDesc* morphDescPointer = morphDescs )
		{
			MeshGlue.SetMeshMorphData(
				mesh.native,
				mesh.VertexCount,
				(IntPtr)morphDescPointer, count,
				morphNameBuilder.ToString() );
		}
	}
}
