using System;
using Sandbox.Rendering;

namespace BorealisTests;

/// <summary>
/// A command list recorded every frame with instanced model draws (a game drawing its grass): the instances are copied into the
/// list's own storage, which <see cref="CommandList.Reset"/> keeps, so recording them again allocates nothing.
/// </summary>
[TestClass, DoNotParallelize]
public class CommandListInstancedTests
{
	[TestMethod, TestCategory( Allocations.Category )]
	public void RecordingInstancedDrawsAgainAllocatesNothing()
	{
		var overlapping = RenderSync.Overlapping;
		RenderSync.Overlapping = false;
		try
		{
			var list = new CommandList( "instanced" );
			var transforms = new Transform[4096];
			for ( int i = 0; i < transforms.Length; i++ ) transforms[i] = new Transform( new Vector3( i, 0, 0 ) );

			void Record()
			{
				list.Reset();
				list.DrawModelInstanced( null, transforms );
				list.DrawModelInstanced( null, transforms.AsSpan( 0, 100 ), 1 );
			}

			Allocations.AssertSettles( "Recording the same draws again", Record, allowedPerPass: 1023 );
		}
		finally
		{
			RenderSync.Overlapping = overlapping;
		}
	}
}
