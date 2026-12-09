using NativeEngine;

namespace Sandbox.Resources;

internal static class VPhysWriter
{
	const ushort RESOURCE_VERSION = 1;

	/// <summary>
	/// Compile a set of bodies into a vphys resource. Returns null if there's nothing to compile.
	/// </summary>
	public static byte[] Write( List<PhysicsBodyBuilder> bodies, List<Surface> surfaces = null )
	{
		var indices = CPhysBodyDescArray.SurfaceIndices( surfaces );
		var descs = CPhysBodyDescArray.Create( bodies, null, indices );

		if ( descs.IsNull )
			return null;

		try
		{
			var physics = MeshGlue.BuildAggregateData( descs );
			if ( physics.IsNull ) return null;

			try
			{
				return WriteResource( MeshGlue.SerializePhysicsDataFromAggregate( physics ) );
			}
			finally
			{
				physics.DestroyStrongHandle();
			}
		}
		finally
		{
			descs.DeleteThis();
		}
	}

	internal static byte[] WriteHeightField( PhysicsShape3d shape )
	{
		var data = MeshGlue.SerializeHeightField( shape );
		if ( data is not { Length: > 0 } )
			throw new InvalidOperationException( "Could not serialize terrain collision." );

		return WriteResource( data );
	}

	static byte[] WriteResource( byte[] data )
	{
		var writer = new ResourceWriter { ResourceVersion = RESOURCE_VERSION };
		if ( data is { Length: > 0 } )
			writer.SetDataBlock( data );

		return writer.ToArray();
	}
}
