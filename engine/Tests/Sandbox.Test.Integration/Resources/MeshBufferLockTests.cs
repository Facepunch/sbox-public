using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ResourceTests;

// A lock handler writes through a span over the buffer's native bytes, so nothing may free or replace them while it runs
[TestClass]
public class MeshBufferLockTests
{
	static Mesh Triangle()
	{
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		var vertices = Enumerable.Range( 0, 3 ).Select( i => new Vertex( new Vector3( i, 0, 0 ) ) ).ToArray();
		mesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 }.AsSpan() );
		return mesh;
	}

	[TestMethod]
	[DataRow( true, DisplayName = "Index buffer" )]
	[DataRow( false, DisplayName = "Vertex buffer" )]
	public void ResizeIsRefusedWhileALockHandlerRunsOnAnotherThread( bool index )
	{
		var mesh = Triangle();
		using var inHandler = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();

		var locker = Task.Run( () =>
		{
			if ( index )
				mesh.LockIndexBuffer( data => { inHandler.Set(); release.Wait( 10000 ); data[0] = 2; } );
			else
				mesh.LockVertexBuffer<Vertex>( data => { inHandler.Set(); release.Wait( 10000 ); data[0] = new Vertex( Vector3.One ); } );
		} );

		Assert.IsTrue( inHandler.Wait( 10000 ), "The handler never ran" );

		var resize = Task.Run( () =>
		{
			if ( index ) mesh.SetIndexBufferSize( 64 );
			else mesh.SetVertexBufferSize( 64 );
		} );

		Assert.AreEqual( 0, Task.WaitAny( [resize], 10000 ), "A resize waited on another thread's lock handler" );
		Assert.IsInstanceOfType<InvalidOperationException>( resize.Exception?.InnerException, "A resize replaced the bytes a lock handler was writing to" );

		release.Set();
		Assert.IsTrue( locker.Wait( 10000 ) );

		if ( index ) mesh.SetIndexBufferSize( 64 );
		else mesh.SetVertexBufferSize( 64 );

		Assert.AreEqual( 64, index ? mesh.IndexCount : mesh.VertexCount );
	}

	// The other buffer, and other meshes, don't wait for a handler that runs a long time
	[TestMethod]
	public void ALockHandlerDoesNotHoldUpTheOtherBuffer()
	{
		var mesh = Triangle();
		using var inHandler = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();

		var locker = Task.Run( () => mesh.LockIndexBuffer( _ => { inHandler.Set(); release.Wait( 30000 ); } ) );
		Assert.IsTrue( inHandler.Wait( 10000 ), "The handler never ran" );

		var write = Task.Run( () => mesh.SetVertexBufferData( new[] { new Vertex( Vector3.One ) }.AsSpan() ) );
		Assert.IsTrue( write.Wait( 5000 ), "A vertex write waited for an index lock handler" );

		release.Set();
		Assert.IsTrue( locker.Wait( 10000 ) );
	}

	[TestMethod]
	[DataRow( true, DisplayName = "Index buffer" )]
	[DataRow( false, DisplayName = "Vertex buffer" )]
	public void AThrowingHandlerUnlocksTheBuffer( bool index )
	{
		var mesh = Triangle();

		Assert.ThrowsException<FormatException>( () =>
		{
			if ( index ) mesh.LockIndexBuffer( _ => throw new FormatException() );
			else mesh.LockVertexBuffer<Vertex>( _ => throw new FormatException() );
		} );

		if ( index ) mesh.SetIndexBufferSize( 64 );
		else mesh.SetVertexBufferSize( 64 );

		Assert.AreEqual( 64, index ? mesh.IndexCount : mesh.VertexCount );
	}
}
