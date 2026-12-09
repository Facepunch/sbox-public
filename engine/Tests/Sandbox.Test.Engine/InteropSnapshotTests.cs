using System;
using System.Runtime.InteropServices;
using NativeEngine;

namespace EngineTests;

/// <summary>
/// Checks the generated cleanup path when decoding one of two owned snapshots fails.
/// </summary>
[TestClass, DoNotParallelize]
public unsafe class InteropSnapshotTests
{
	[StructLayout( LayoutKind.Sequential )]
	private struct NativeResult
	{
		internal IntPtr Data;
		internal int Bytes;
		internal uint Owned;
	}

	private static int positionFrees;
	private static int indexFrees;

	/// <summary>
	/// Simulate the native producer and observe both release calls without allocating native storage.
	/// </summary>
	[TestMethod]
	public void ReleasesBothSnapshotsWhenFirstHasInvalidLength()
	{
		var previousSnapshot = IPhysicsShape.__N.IPhysicsShape_GetTriangulation;
		var previousFree = InteropMemory.__N.glblntrpMmry_Free;
		try
		{
			positionFrees = indexFrees = 0;
			IPhysicsShape.__N.IPhysicsShape_GetTriangulation =
				(delegate* unmanaged< IntPtr, out InteropData, out InteropData, void >)(delegate* unmanaged< IntPtr, NativeResult*, NativeResult*, void >)&Snapshot;
			InteropMemory.__N.glblntrpMmry_Free = &RecordFree;
			IPhysicsShape shape = (IntPtr)1;

			Assert.ThrowsException<InvalidOperationException>( () => shape.GetTriangulation( out _, out _ ) );
			Assert.AreEqual( 1, positionFrees );
			Assert.AreEqual( 1, indexFrees );
		}
		finally
		{
			InteropMemory.__N.glblntrpMmry_Free = previousFree;
			IPhysicsShape.__N.IPhysicsShape_GetTriangulation = previousSnapshot;
		}
	}

	[UnmanagedCallersOnly]
	private static void Snapshot( IntPtr self, NativeResult* positions, NativeResult* indices )
	{
		// The invalid positions length fails before reading the payload. The indices are empty.
		*positions = new NativeResult { Data = (IntPtr)1, Bytes = 1, Owned = 1 };
		*indices = new NativeResult { Data = (IntPtr)2, Bytes = 0, Owned = 1 };
	}

	[UnmanagedCallersOnly]
	private static void RecordFree( IntPtr data )
	{
		if ( data == (IntPtr)1 ) positionFrees++;
		if ( data == (IntPtr)2 ) indexFrees++;
	}
}
