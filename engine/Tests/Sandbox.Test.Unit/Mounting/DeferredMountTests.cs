using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Mounting;
using ResourceLoader = Sandbox.Mounting.ResourceLoader;

namespace Mounting;

[TestClass]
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
