using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Mounting;
using ResourceLoader = Sandbox.Mounting.ResourceLoader;

namespace Mounting;

[TestClass, DoNotParallelize]
public class DeferredMountTests
{
	const string Path = "mount://deferred/models/example.vmdl";

	sealed class Loader : ResourceLoader
	{
		public bool WasShutdown;
		protected override void Shutdown() => WasShutdown = true;
	}

	sealed class TestMount : BaseGameMount
	{
		public override string Ident => "deferred";
		public override string Title => "Deferred";
		public int Registrations;
		public int Shutdowns;
		public bool Fail;
		public bool FailResult;
		public bool AddSecond;
		public Action AfterFirst;
		public Func<Task> Complete;
		public Loader Entry;

		public TestMount() => IsInstalled = true;
		protected override void Initialize( InitializeContext context ) => IsInstalled = true;
		protected override void Shutdown() => Shutdowns++;
		protected override Task Mount( MountContext context )
		{
			IsMounted = false;
			Interlocked.Increment( ref Registrations );
			Entry = new Loader();
			context.Add( ResourceType.Model, "models/example.vmdl", Entry );
			Assert.AreSame( Entry, GetByPath( Path ), "Registration can look up entries it has already added." );
			AfterFirst?.Invoke();
			if ( AddSecond ) context.Add( ResourceType.Model, "models/second.vmdl", new Loader() );
			if ( Fail ) throw new InvalidOperationException( "Registration failed" );
			return Finish();
		}

		async Task Finish()
		{
			if ( Complete is not null ) await Complete();
			IsMounted = !FailResult;
		}
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task PreparationReturnsImmediatelyAndSharesOneCompleteIndex()
	{
		using var entered = new ManualResetEventSlim();
		var release = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var mount = new TestMount { AddSecond = true, Complete = () => { entered.Set(); return release.Task; } };
		await mount.MountInternal();
		var pending = mount.PrepareAsync();
		try
		{
			Assert.IsTrue( entered.Wait( 5000 ) );
			Assert.IsFalse( pending.IsCompleted, "The caller can continue while Mount is still running." );
			Assert.AreSame( pending, mount.PrepareAsync(), "Concurrent callers share the in-flight preparation." );
		}
		finally { release.TrySetResult(); }
		Assert.IsTrue( await pending.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
		Assert.IsTrue( await mount.PrepareAsync() );
		Assert.AreEqual( 1, mount.Registrations );
		Assert.AreEqual( 2, mount.Resources.Count );
		Assert.AreEqual( 2, mount.RootFolder.GetAllFilesRecursive().Count() );
		mount.ShutdownInternal();
	}

	[TestMethod]
	public async Task PreparationDoesNotEnableMountsAndCanRetryAfterFailure()
	{
		var mount = new TestMount { Fail = true };
		Assert.IsFalse( await mount.PrepareAsync() );
		Assert.AreEqual( 0, mount.Registrations );
		await mount.MountInternal();
		Assert.IsFalse( await mount.PrepareAsync() );
		Assert.IsTrue( mount.Entry.WasShutdown );
		Assert.IsFalse( await mount.PrepareAsync() );
		Assert.AreEqual( 1, mount.Registrations );
		mount.Fail = false;
		await mount.MountInternal();
		Assert.IsTrue( await mount.PrepareAsync() );
		Assert.AreEqual( 2, mount.Registrations );
		mount.ShutdownInternal();
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task QueuedPreparationDoesNotIndexAReenabledMount()
	{
		using var entered = new CountdownEvent( 2 );
		var release = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var blockers = Enumerable.Range( 0, 2 ).Select( _ => new TestMount { Complete = () => { entered.Signal(); return release.Task; } } ).ToArray();
		foreach ( var blocker in blockers ) await blocker.MountInternal();
		var running = blockers.Select( x => x.PrepareAsync() ).ToArray();
		var mount = new TestMount();
		Task<bool> obsolete = null;
		try
		{
			Assert.IsTrue( entered.Wait( 5000 ) );
			await mount.MountInternal();
			obsolete = mount.PrepareAsync();
			Assert.IsFalse( obsolete.IsCompleted );
			mount.ShutdownInternal();
			await mount.MountInternal();
		}
		finally { release.TrySetResult(); }
		Assert.IsFalse( await obsolete.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
		Assert.AreEqual( 0, mount.Registrations, "An old request must not prepare a new enable/refresh lifecycle." );
		Assert.IsTrue( await mount.PrepareAsync() );
		Assert.AreEqual( 1, mount.Registrations );
		await Task.WhenAll( running );
		foreach ( var blocker in blockers ) blocker.ShutdownInternal();
		mount.ShutdownInternal();
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task PreparationCanAwaitItselfAndQueuedDependenciesWhenAllSlotsAreBusy()
	{
		using var entered = new CountdownEvent( 2 );
		var release = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var dependency = new TestMount();
		dependency.Complete = async () =>
		{
			Assert.IsTrue( await Task.Run( () => dependency.PrepareAsync() ) );
			Assert.AreSame( dependency.Entry, dependency.GetByPath( Path ) );
		};
		await dependency.MountInternal();
		var mounts = Enumerable.Range( 0, 2 ).Select( _ => new TestMount
		{
			Complete = async () =>
		{
			entered.Signal();
			await release.Task;
			Assert.IsTrue( await dependency.PrepareAsync() );
		}
		} ).ToArray();
		foreach ( var mount in mounts ) await mount.MountInternal();
		var running = mounts.Select( x => x.PrepareAsync() ).ToArray();
		Task<bool> queued = null;
		try
		{
			Assert.IsTrue( entered.Wait( 5000 ) );
			queued = dependency.PrepareAsync();
			Assert.IsFalse( queued.IsCompleted );
		}
		finally { release.TrySetResult(); }
		Assert.IsTrue( (await Task.WhenAll( running.Append( queued ) ).WaitAsync( TimeSpan.FromSeconds( 5 ) )).All( x => x ) );
		Assert.AreEqual( 1, dependency.Registrations );
		foreach ( var mount in mounts ) mount.ShutdownInternal();
		dependency.ShutdownInternal();
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task FirstSynchronousLookupRunsDependenciesInlineWhenAllSlotsAreBusy()
	{
		using var entered = new CountdownEvent( 2 );
		var release = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var busy = Enumerable.Range( 0, 2 ).Select( _ => new TestMount { Complete = async () => { entered.Signal(); await release.Task; } } ).ToArray();
		foreach ( var mount in busy ) await mount.MountInternal();
		var running = busy.Select( x => x.PrepareAsync() ).ToArray();

		var dependency = new TestMount();
		await dependency.MountInternal();
		var indexed = new TestMount { Complete = async () => Assert.IsTrue( await dependency.PrepareAsync() ) };
		await indexed.MountInternal();

		try
		{
			Assert.IsTrue( entered.Wait( 5000 ) );
			var entry = await Task.Run( () => indexed.GetByPath( Path ) ).WaitAsync( TimeSpan.FromSeconds( 5 ) );
			Assert.AreSame( indexed.Entry, entry );
			Assert.IsTrue( indexed.IsIndexed );
			Assert.IsTrue( dependency.IsIndexed );
		}
		finally { release.TrySetResult(); }

		Assert.IsTrue( (await Task.WhenAll( running ).WaitAsync( TimeSpan.FromSeconds( 5 ) )).All( x => x ) );
		foreach ( var mount in busy.Append( indexed ).Append( dependency ) ) mount.ShutdownInternal();
	}

	[TestMethod]
	public async Task ShippedThumbnailLookupDoesNotPrepareTheMount()
	{
		var files = new MemoryFileSystem();
		var mount = new TestMount();
		mount.Register( files );
		await mount.MountInternal();
		var hash = "models/example.vmdl".Md5()[..16];
		mount.ThumbsFileSystem.WriteAllText( $"{hash}.vtex_c", "thumbnail" );
		var expected = $"{hash}.vtex_c";
		Assert.AreEqual( expected, Sandbox.TextureLoader.ThumbLoader.GetShippedThumbnailPath( mount, Path ) );
		Assert.AreEqual( expected, Sandbox.TextureLoader.ThumbLoader.GetShippedThumbnailPath( mount, Path.ToUpperInvariant() + "_c" ) );
		Assert.IsNull( Sandbox.TextureLoader.ThumbLoader.GetShippedThumbnailPath( mount, "mount://deferred/models/missing.vmdl" ) );
		Assert.IsNull( Sandbox.TextureLoader.ThumbLoader.GetShippedThumbnailPath( mount, "mount://other/models/example.vmdl" ) );
		Assert.AreEqual( 0, mount.Registrations );
		mount.ShutdownInternal();
		mount.Unregister();
		files.Dispose();
	}

	[TestMethod]
	[DataRow( "path" )]
	[DataRow( "resources" )]
	[DataRow( "type" )]
	[DataRow( "folders" )]
	public async Task FirstAccessRegistersResources( string access )
	{
		var mount = new TestMount();
		await mount.MountInternal();
		Assert.IsTrue( mount.IsMounted );
		Assert.AreEqual( 0, mount.Registrations );
		try
		{
			ResourceLoader entry = access switch
			{
				"path" => mount.GetByPath( Path ),
				"resources" => mount.Resources.Single(),
				"type" => mount.GetAll( ResourceType.Model ).Single(),
				_ => mount.RootFolder.GetAllFilesRecursive().Single()
			};
			Assert.AreSame( mount.Entry, entry );
			Assert.AreSame( entry, mount.GetByPath( Path.ToUpperInvariant() ) );
			Assert.AreSame( entry, mount.GetByPath( Path + "_c" ) );
			Assert.AreEqual( 1, mount.Registrations );
			Assert.AreEqual( "models", entry.Folder.Path );
			Assert.AreSame( entry, mount.RootFolder.GetAllFilesRecursive().Single() );
		}
		finally { mount.ShutdownInternal(); }
	}

	[TestMethod]
	public async Task UnusedMountCanBeDisabledAndEnabledWithoutIndexing()
	{
		var mount = new TestMount();
		await mount.MountInternal();
		mount.ShutdownInternal();
		Assert.IsNull( mount.GetByPath( Path ) );
		Assert.AreEqual( 0, mount.Resources.Count );
		Assert.IsNull( mount.RootFolder );
		Assert.AreEqual( 0, mount.Registrations );
		await mount.MountInternal();
		Assert.AreEqual( 0, mount.Shutdowns );
		Assert.AreEqual( 0, mount.Registrations );
		Assert.IsNotNull( mount.GetByPath( Path ) );
		mount.ShutdownInternal();
		Assert.IsTrue( mount.Entry.WasShutdown );
		Assert.AreEqual( 1, mount.Shutdowns );
	}

	[TestMethod]
	public async Task RefreshAndDisposalDoNotShutDownAnUnusedMount()
	{
		var mount = new TestMount();
		await mount.MountInternal();
		await mount.RefreshInternal();
		mount.ShutdownInternal();
		mount.ShutdownInternal();
		Assert.AreEqual( 0, mount.Registrations );
		Assert.AreEqual( 0, mount.Shutdowns );
	}

	[TestMethod]
	public void RemovingNeverEnabledMountsDoesNotNotifyDisabled()
	{
		using var host = new MountHost( new Configuration() );
		var changes = 0;
		host.MountStateChanged = _ => changes++;
		host.Initialize( typeof( TestMount ), null );
		Assert.IsNotNull( host.GetSource( "deferred" ) );
		host.UnregisterTypes( typeof( TestMount ).Assembly );
		host.Initialize( typeof( TestMount ), null );
		host.Dispose();
		Assert.AreEqual( 0, changes );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public async Task ShutdownNotifiesOnceForAnEnabledMount( bool index )
	{
		using var host = new MountHost( new Configuration() );
		var mount = new TestMount();
		mount.InitializeInternal( host );
		var states = new System.Collections.Generic.List<bool>();
		host.MountStateChanged = source => states.Add( source.IsMounted );
		await mount.MountInternal();
		if ( index ) Assert.IsNotNull( mount.GetByPath( Path ) );
		mount.ShutdownInternal();
		mount.ShutdownInternal();
		CollectionAssert.AreEqual( new[] { true, false }, states.ToArray() );
		Assert.AreEqual( index ? 1 : 0, mount.Shutdowns );
	}

	[TestMethod]
	public async Task FailedIndexNotifiesDisabledOnlyOnce()
	{
		using var host = new MountHost( new Configuration() );
		var mount = new TestMount { Fail = true };
		mount.InitializeInternal( host );
		var states = new System.Collections.Generic.List<bool>();
		host.MountStateChanged = source => states.Add( source.IsMounted );
		await mount.MountInternal();
		Assert.IsNull( mount.GetByPath( Path ) );
		mount.ShutdownInternal();
		CollectionAssert.AreEqual( new[] { true, false }, states.ToArray() );
	}

	[TestMethod]
	public async Task FailedIndexIsShutDownExactlyOnce()
	{
		var mount = new TestMount { Fail = true };
		await mount.MountInternal();
		Assert.IsNull( mount.GetByPath( Path ) );
		Assert.AreEqual( 1, mount.Shutdowns );
		mount.ShutdownInternal();
		Assert.AreEqual( 1, mount.Shutdowns );
	}

	[TestMethod]
	public async Task ConcurrentLookupsUseOneCompleteIndex()
	{
		var mount = new TestMount();
		await mount.MountInternal();
		try
		{
			var entries = await Task.WhenAll( Enumerable.Range( 0, 32 ).Select( _ => Task.Run( () => mount.GetByPath( Path ) ) ) );
			Assert.AreEqual( 1, mount.Registrations );
			Assert.IsTrue( entries.All( x => ReferenceEquals( x, mount.Entry ) ) );
			Assert.AreEqual( 1, mount.RootFolder.GetAllFilesRecursive().Count() );
		}
		finally { mount.ShutdownInternal(); }
	}

	[TestMethod]
	public async Task FailedRegistrationDiscardsPartialIndexAndCanBeRetried()
	{
		var mount = new TestMount { Fail = true };
		await mount.MountInternal();
		Assert.IsNull( mount.GetByPath( Path ) );
		Assert.IsFalse( mount.IsMounted );
		Assert.IsTrue( mount.Entry.WasShutdown );
		Assert.AreEqual( 0, mount.Resources.Count );
		mount.Fail = false;
		await mount.MountInternal();
		Assert.IsNotNull( mount.GetByPath( Path ) );
		Assert.AreEqual( 2, mount.Registrations );
		mount.ShutdownInternal();
	}

	[TestMethod]
	public async Task RefreshDiscardsIndexUntilNextAccess()
	{
		var mount = new TestMount();
		await mount.MountInternal();
		var first = mount.GetByPath( Path );
		await mount.RefreshInternal();
		Assert.IsTrue( ((Loader)first).WasShutdown );
		Assert.IsTrue( mount.IsMounted );
		Assert.AreEqual( 1, mount.Registrations );
		Assert.AreNotSame( first, mount.GetByPath( Path ) );
		Assert.AreEqual( 2, mount.Registrations );
		mount.ShutdownInternal();
	}

	[TestMethod]
	public async Task UnsuccessfulMountDiscardsPartialResources()
	{
		var mount = new TestMount { FailResult = true };
		await mount.MountInternal();
		Assert.IsNull( mount.GetByPath( Path ) );
		Assert.IsFalse( mount.IsMounted );
		Assert.IsTrue( mount.Entry.WasShutdown );
		Assert.AreEqual( 0, mount.Resources.Count );
		Assert.AreEqual( 1, mount.Registrations, "Failure is not retried on each lookup." );
	}

	[TestMethod]
	[Timeout( 5000 )]
	public async Task AwaitedWorkCanLookUpResourcesWithoutDeadlocking()
	{
		var mount = new TestMount();
		var caller = Environment.CurrentManagedThreadId;
		mount.Complete = async () =>
		{
			await Task.Yield();
			Assert.AreEqual( caller, Environment.CurrentManagedThreadId );
			Assert.AreSame( mount.Entry, mount.GetByPath( Path ) );
			await Task.Run( () => Assert.AreSame( mount.Entry, mount.GetByPath( Path ) ) ).ConfigureAwait( false );
			Assert.AreSame( mount.Entry, mount.GetByPath( Path ) );
		};
		await mount.MountInternal();
		Assert.IsNotNull( mount.GetByPath( Path ) );
		Assert.IsTrue( mount.IsMounted );
		mount.ShutdownInternal();
	}

	[TestMethod]
	[Timeout( 5000 )]
	public async Task CancelledAsyncMountDiscardsPartialResources()
	{
		var mount = new TestMount { Complete = async () => { await Task.Yield(); throw new OperationCanceledException(); } };
		await mount.MountInternal();
		Assert.IsNull( mount.GetByPath( Path ) );
		Assert.IsFalse( mount.IsMounted );
		Assert.IsTrue( mount.Entry.WasShutdown );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	[Timeout( 10000 )]
	public async Task OtherQueriesAndShutdownWaitForTheCompleteIndex( bool shutdown )
	{
		using var entered = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var mount = new TestMount { AddSecond = true, AfterFirst = () => { entered.Set(); Assert.IsTrue( release.Wait( 5000 ) ); } };
		await mount.MountInternal();
		var first = Task.Run( () => mount.GetByPath( Path ) );
		Assert.IsTrue( entered.Wait( 5000 ) );
		Assert.IsTrue( mount.IsMounted, "The plugin's success flag must not disable an in-flight mount." );
		int count = -1;
		var second = new Thread( () =>
		{
			if ( shutdown ) mount.ShutdownInternal();
			else count = mount.Resources.Count;
		} );
		second.Start();
		try
		{
			Assert.IsTrue( SpinWait.SpinUntil( () => !second.IsAlive || (second.ThreadState & ThreadState.WaitSleepJoin) != 0, 5000 ) );
			Assert.IsTrue( second.IsAlive, "An unrelated caller must wait for Mount to finish." );
		}
		finally { release.Set(); }
		await first;
		Assert.IsTrue( second.Join( 5000 ) );
		Assert.AreEqual( 1, mount.Registrations );
		if ( shutdown )
		{
			Assert.IsFalse( mount.IsMounted );
			Assert.IsTrue( mount.Entry.WasShutdown );
			Assert.AreEqual( 0, mount.Resources.Count );
		}
		else
		{
			Assert.AreEqual( 2, count );
			mount.ShutdownInternal();
		}
	}
}
