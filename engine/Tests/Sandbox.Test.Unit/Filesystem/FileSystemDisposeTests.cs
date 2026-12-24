using System;
using System.Threading;

namespace FilesystemTests;

/// <summary>
/// Filesystem shutdown must allow background change callbacks to finish.
/// </summary>
[TestClass]
public class FileSystemDisposeTests
{
	private sealed class CallbackFileSystem : Zio.FileSystems.MemoryFileSystem
	{
		internal Action BeforeDispose { get; set; }

		/// <inheritdoc />
		protected override void Dispose( bool disposing )
		{
			if ( disposing )
				BeforeDispose?.Invoke();

			base.Dispose( disposing );
		}
	}

	/// <summary>
	/// A mounted filesystem may be disposed before or after its other mount targets.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void DisposedMountIsRemovedFromEveryParent( bool disposeNetworkFirst )
	{
		var menu = new AggregateFileSystem();
		var network = new AggregateFileSystem();
		var package = new MemoryFileSystem();
		package.WriteAllText( "hat.txt", "preview" );

		menu.Mount( package );
		network.Mount( package );
		Assert.IsTrue( menu.FileExists( "hat.txt" ) && network.FileExists( "hat.txt" ) );

		if ( disposeNetworkFirst ) network.Dispose();
		package.Dispose();

		Assert.AreEqual( 0, menu.FileCount );
		if ( !disposeNetworkFirst )
		{
			Assert.AreEqual( 0, network.FileCount );
			network.Dispose();
		}

		menu.Dispose();
	}

	/// <summary>
	/// Backend disposal may join an event worker. It must run outside the change lock, and a late callback must not
	/// requeue the disposed filesystem.
	/// </summary>
	[TestMethod]
	public void DisposalDoesNotHoldTheChangeCallbackLock()
	{
		using var backend = new CallbackFileSystem();
		var filesystem = new BaseFileSystem( backend );
		filesystem.AddChangedFile( "pending.txt" );

		backend.BeforeDispose = () =>
		{
			Assert.IsFalse( Monitor.IsEntered( FileWatch.WithChanges ), "Backend disposal must not hold the change callback lock." );
			filesystem.AddChangedFile( "late.txt" );
		};

		filesystem.Dispose();
		Assert.IsFalse( filesystem.IsValid );

		lock ( FileWatch.WithChanges )
		{
			Assert.AreEqual( 0, filesystem.changedFiles.Count );
			Assert.IsFalse( FileWatch.WithChanges.Contains( filesystem ) );
		}
	}
}
