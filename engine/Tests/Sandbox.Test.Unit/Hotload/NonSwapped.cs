using CompilingTests.CodeAccess;
using Mono.Cecil;
using Sandbox.Upgraders;
using Sandbox.Utility;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace HotloadTests;

/// <summary>
/// Swapped instances referenced from an assembly that isn't swapped, like this one. Each test keeps its roots in
/// its own static class and only watches that, so the tests can still run in parallel. Tests clear their roots
/// when they finish, so they don't keep old fixture assemblies alive for the rest of the run.
/// </summary>
[TestClass]
public class NonSwappedTest : HotloadFixtureTestBase
{
	[DisableAutoCreation]
	private sealed class StartHook( Action start ) : SkipUpgrader
	{
		/// <summary>
		/// Only the start hook participates in this test.
		/// </summary>
		public override bool ShouldProcessType( Type type ) => false;

		protected override void OnHotloadStart() => start();
	}

	/// <summary>
	/// A start hook that fails once leaves the outgoing roots in place for the next attempt.
	/// </summary>
	[TestMethod]
	public async Task StartFailureCanRetryQueuedSwap()
	{
		using var fixture = await CreateFixtureAsync( "public class Marker : IHotloadTestFixture;" );
		await fixture.BuildNewAsync();
		var hotload = fixture.CreateHotload();
		hotload.WatchAssembly( fixture.OldAssembly );
		var starts = 0;
		hotload.AddUpgrader( new StartHook( () =>
		{
			if ( ++starts == 1 ) throw new InvalidOperationException( "First start failed" );
		} ) );

		Assert.ThrowsException<InvalidOperationException>( () => hotload.UpdateReferences() );
		Assert.IsTrue( hotload.WatchedAssemblies.Contains( fixture.OldAssembly ) );
		Assert.AreSame( fixture.NewAssembly, hotload.GetQueuedAssemblyReplacements()[fixture.OldAssembly] );

		var result = hotload.UpdateReferences();

		Assert.IsTrue( result.Success );
		Assert.AreSame( fixture.NewAssembly, fixture.Instance.GetType().Assembly );
		Assert.IsTrue( hotload.WatchedAssemblies.Contains( fixture.NewAssembly ) );
		Assert.IsFalse( hotload.WatchedAssemblies.Contains( fixture.OldAssembly ) );
	}

	private static class ObjectFieldRoots
	{
		public static object ObjectField;
	}

	[TestMethod]
	public async Task ObjectFieldInNonSwappedType()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class ObjectFieldInNonSwappedType : IHotloadTestFixture;
			""" );

		try
		{
			ObjectFieldRoots.ObjectField = fixture.OldInstance;

			await fixture.HotloadAsync( configure: x => WatchStatics( x, typeof( ObjectFieldRoots ) ) );

			Assert.AreSame( fixture.Instance, ObjectFieldRoots.ObjectField );
		}
		finally
		{
			ObjectFieldRoots.ObjectField = null;
		}
	}

	private static class SuspendedRuntimeAsyncRoots
	{
		public static object[] Values;
	}

	/// <summary>A stream whose reads never complete, leaving a reader suspended.</summary>
	private sealed class PendingStream : System.IO.Stream
	{
		private readonly TaskCompletionSource<int> _never = new();
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => 0;
		public override long Position { get; set; }
		public override void Flush() { }
		public override int Read( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
		public override Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken token ) => _never.Task;
		public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken token = default ) => new( _never.Task );
		public override long Seek( long offset, System.IO.SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
	}

	/// <summary>
	/// A suspended runtime-async method in the BCL (here <see cref="System.IO.Stream.CopyToAsync(System.IO.Stream)"/>)
	/// keeps its state in runtime-generated continuations, whose GetType() throws. Hotload passes over them.
	/// </summary>
	[TestMethod]
	public async Task SuspendedRuntimeAsyncContinuations()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class SuspendedRuntimeAsyncContinuations : IHotloadTestFixture;
			""" );

		using var source = new PendingStream();

		try
		{
			var suspended = source.CopyToAsync( System.IO.Stream.Null );
			Assert.IsFalse( suspended.IsCompleted );
			SuspendedRuntimeAsyncRoots.Values = [fixture.OldInstance, suspended];

			await fixture.HotloadAsync( configure: x => WatchStatics( x, typeof( SuspendedRuntimeAsyncRoots ) ) );

			Assert.AreSame( fixture.Instance, SuspendedRuntimeAsyncRoots.Values[0] );
			Assert.AreSame( suspended, SuspendedRuntimeAsyncRoots.Values[1] );
		}
		finally
		{
			SuspendedRuntimeAsyncRoots.Values = null;
		}
	}

	/// <summary>
	/// State declared by a non-swapped base type moves to the replacement. Something hotload can't see into may still
	/// hold the old instance, and it must not be left as a second owner.
	/// </summary>
	[TestMethod]
	public async Task NonSwappedBaseStateMoves()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class NonSwappedBaseStateMoves : HotloadTests.NonSwappedOwner, IHotloadTestFixture
			{
				public int Own;
			}
			""" );

		var resource = new object();
		var oldInstance = (NonSwappedOwner)fixture.OldInstance;

		oldInstance.Handle = 42;
		oldInstance.Resource = resource;
		SetField( oldInstance, "Own", 7 );

		await fixture.HotloadAsync();

		var newInstance = (NonSwappedOwner)fixture.Instance;

		Assert.AreNotSame( oldInstance, newInstance );
		Assert.AreEqual( 42, newInstance.Handle );
		Assert.AreSame( resource, newInstance.Resource );
		Assert.AreEqual( 7, GetField( newInstance, "Own" ) );

		Assert.AreEqual( 0, oldInstance.Handle );
		Assert.IsNull( oldInstance.Resource );
	}

	private static class GenericOwnerRoots
	{
		public static object Owner;
	}

	[TestMethod]
	public async Task NonSwappedGenericStateMoves()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class NonSwappedGenericStateMoves : IHotloadTestFixture;
			""" );

		try
		{
			var oldType = typeof( NonSwappedOwner<> ).MakeGenericType( fixture.OldInstance.GetType() );
			var oldInstance = Activator.CreateInstance( oldType );

			SetField( oldInstance, "Handle", 42 );
			SetField( oldInstance, "Value", fixture.OldInstance );
			GenericOwnerRoots.Owner = oldInstance;

			await fixture.HotloadAsync( configure: x => WatchStatics( x, typeof( GenericOwnerRoots ) ) );

			var newInstance = GenericOwnerRoots.Owner;

			Assert.AreNotSame( oldInstance, newInstance );
			Assert.AreEqual( 42, GetField( newInstance, "Handle" ) );
			Assert.AreSame( fixture.Instance, GetField( newInstance, "Value" ) );

			Assert.AreEqual( 0, GetField( oldInstance, "Handle" ) );
			Assert.IsNull( GetField( oldInstance, "Value" ) );
		}
		finally
		{
			GenericOwnerRoots.Owner = null;
		}
	}

	private static class StaticEventRoots
	{
		public static event Action ExampleEvent;

		public static Action Handlers => ExampleEvent;

		public static void Add( Action handler ) => ExampleEvent += handler;

		public static void Clear() => ExampleEvent = null;
	}

	/// <summary>
	/// Static delegate fields / events in non-swapped types must have their values replaced.
	/// </summary>
	[TestMethod]
	public async Task StaticEventInNonSwappedType()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class StaticEventInNonSwappedType : IHotloadTestFixture;

			public static class StaticHandlerClass
			{
				public static void Handler()
				{
					System.Console.WriteLine( "Hello, world!" );
				}
			}
			""" );

		try
		{
			StaticEventRoots.Add( fixture.GetType( "StaticHandlerClass" ).GetMethod( "Handler" )!.CreateDelegate<Action>() );

			Assert.AreEqual( fixture.OldAssembly, StaticEventRoots.Handlers?.Method.DeclaringType?.Assembly );

			await fixture.HotloadAsync( configure: x => WatchStatics( x, typeof( StaticEventRoots ) ) );

			Assert.AreEqual( fixture.GetType( "StaticHandlerClass" ), StaticEventRoots.Handlers?.Method.DeclaringType );
		}
		finally
		{
			StaticEventRoots.Clear();
		}
	}

	// Like the runtime's socket engine: an object holding a queue that another thread keeps its own reference to
	private sealed class QueueOwner
	{
		public ConcurrentQueue<object> Queue = new();
	}

	private static class ConcurrentQueueRoots
	{
		public static QueueOwner Owner;
	}

	/// <summary>
	/// A queue whose type wasn't swapped stays the same queue, with its items upgraded in place: a thread holding its
	/// own reference to it (the runtime's socket engine's event loop) goes on enqueuing where its owner dequeues.
	/// </summary>
	[TestMethod]
	public async Task NonSwappedConcurrentQueueStaysTheSameQueue()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class NonSwappedConcurrentQueueStaysTheSameQueue : IHotloadTestFixture;
			""" );

		try
		{
			var owner = ConcurrentQueueRoots.Owner = new QueueOwner();
			var queue = owner.Queue;
			queue.Enqueue( "kept" );
			queue.Enqueue( fixture.OldInstance );

			await fixture.HotloadAsync( configure: x => WatchStatics( x, typeof( ConcurrentQueueRoots ) ) );

			Assert.AreSame( queue, owner.Queue );
			var items = queue.ToArray();
			Assert.AreEqual( 2, items.Length );
			Assert.AreEqual( "kept", items[0] );
			Assert.AreSame( fixture.Instance, items[1] );
		}
		finally
		{
			ConcurrentQueueRoots.Owner = null;
		}
	}

	private static class ReadonlyHashSetRoots
	{
		public static readonly HashSet<object> InitOnlyHashSet = new();
	}

	[TestMethod]
	public async Task ReadonlyHashSetField()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class ReadonlyHashSetField : IHotloadTestFixture;
			""" );

		try
		{
			ReadonlyHashSetRoots.InitOnlyHashSet.Add( "Hello" );
			ReadonlyHashSetRoots.InitOnlyHashSet.Add( "World" );

			await fixture.HotloadAsync( configure: x => WatchStatics( x, typeof( ReadonlyHashSetRoots ) ) );

			Assert.AreEqual( 2, ReadonlyHashSetRoots.InitOnlyHashSet.Count );
		}
		finally
		{
			ReadonlyHashSetRoots.InitOnlyHashSet.Clear();
		}
	}

	private static class HashSetExRoots
	{
		public static HashSetEx<object> HashSetEx;
	}

	/// <summary>
	/// HashSetEx must gracefully handle items being removed during hotload
	/// because their types don't exist in the new assembly.
	/// </summary>
	[TestMethod]
	public async Task HashSetExRemovedItem()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class HashSetExRemovedItem : IHotloadTestFixture;

			-public class RemovedClass;
			+public class AddedClass;
			""" );

		try
		{
			HashSetExRoots.HashSetEx = new HashSetEx<object>();
			HashSetExRoots.HashSetEx.Add( Activator.CreateInstance( fixture.GetType( "RemovedClass" ) ) );
			HashSetExRoots.HashSetEx.Add( new object() );

			Assert.AreEqual( 2, HashSetExRoots.HashSetEx.Count );
			Assert.AreEqual( 2, HashSetExRoots.HashSetEx.List.Count );

			await fixture.HotloadAsync( configure: x => WatchStatics( x, typeof( HashSetExRoots ) ) );

			Assert.AreEqual( 1, HashSetExRoots.HashSetEx.Count );
			Assert.AreEqual( 1, HashSetExRoots.HashSetEx.List.Count );
		}
		finally
		{
			HashSetExRoots.HashSetEx = null;
		}
	}

	/// <summary>
	/// Test lambdas declared in a non-swapped assembly. These should be preserved.
	/// </summary>
	[TestMethod]
	public async Task NonSwappedLambda()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class NonSwappedLambda : IHotloadTestFixture
			{
				public System.Action ActionSimple;
			}
			""" );

		var testString = "";
		Action action = () => testString = "Action Simple!";

		SetField( fixture.OldInstance, "ActionSimple", action );

		await fixture.HotloadAsync();

		// Delegate was created in a non-hotloaded assembly, so should be the same instance after

		Assert.AreSame( action, GetField( fixture.Instance, "ActionSimple" ) );
		Assert.AreEqual( "", testString );

		((Action)GetField( fixture.Instance, "ActionSimple" ))();

		Assert.AreEqual( "Action Simple!", testString );
	}

	/// <summary>
	/// Tests a lambda defined in a non-swapped assembly that captures a delegate to a swapped method.
	/// </summary>
	[TestMethod]
	public async Task NonSwappedLambdaCapturingMethodGroup()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			using System;

			public class NonSwappedLambdaCapturingMethodGroup : IHotloadTestFixture
			{
				public Action Action;
				public int IntValue;

				public void TestMethod()
				{
			-		IntValue = 1;
			+		IntValue = 2;
				}

				void IHotloadTestFixture.Test()
				{
					Assert.AreEqual( 0, IntValue );
			+
			+		Action();
			+
			+		Assert.AreEqual( 2, IntValue );
				}
			}
			""" );

		var action = (Action)Delegate.CreateDelegate( typeof( Action ), fixture.OldInstance, "TestMethod" );

		SetField( fixture.OldInstance, "Action", (Action)(() => action()) );

		await fixture.HotloadAsync();

		Assert.AreEqual( 0, GetField( fixture.OldInstance, "IntValue" ) );
	}

	private static class PackageResolverRoots
	{
		/// <summary>
		/// Stands in for <c>PackageManager.AssemblyResolver</c>: a static the hotload walks while it resolves through it.
		/// </summary>
		public static PackageAssemblyResolver Resolver;
	}

	/// <summary>
	/// A package assembly added before a hotload is only parsed when the hotload first asks for it. That has to
	/// work mid-swap, while the hotload is also walking the resolver's own fields.
	/// </summary>
	[TestMethod]
	public async Task QueuedPackageAssembly_ResolvesDuringHotload()
	{
		const string gameName = "package.hotload.game";

		// A lambda from the swapped assembly makes the hotload read its Cecil definitions

		using var fixture = await CreateFixtureAsync(
			"""
			using System;

			public class QueuedPackageAssembly : IHotloadTestFixture
			{
				public int IntField;
				public Action ActionSimple;

				public Action CreateAction( int value )
				{
					return () => IntField = value;
				}

				void IHotloadTestFixture.Test()
				{
			-		ActionSimple = CreateAction( 50 );
			+		Assert.IsNotNull( ActionSimple );
				}
			}
			""" );

		using var resolver = PackageResolverRoots.Resolver = new PackageAssemblyResolver();

		try
		{
			resolver.AddAssembly( PackageAssemblyResolverTest.Compile( gameName, "public sealed class Game { }" ), gameName );

			ResolveAlongside resolveAlongside = null;

			await fixture.HotloadAsync( configure: hotload =>
			{
				WatchStatics( hotload, typeof( PackageResolverRoots ) );

				resolveAlongside = new ResolveAlongside( hotload.AssemblyResolver,
					() => resolver.Resolve( new AssemblyNameReference( gameName, new Version( 0, 0, 0, 0 ) ) ) );

				hotload.AssemblyResolver = resolveAlongside;
			} );

			Assert.IsTrue( resolveAlongside.Calls > 0, "Hotload never resolved anything, so this tests nothing" );
		}
		finally
		{
			PackageResolverRoots.Resolver = null;
		}
	}

	/// <summary>
	/// Resolves the package assembly every time the hotload resolves anything, like a game's lambdas do.
	/// </summary>
	private sealed class ResolveAlongside( IAssemblyResolver inner, Action alongside ) : IAssemblyResolver
	{
		public int Calls { get; private set; }

		public AssemblyDefinition Resolve( AssemblyNameReference name )
		{
			Calls++;
			alongside();
			return inner.Resolve( name );
		}

		public AssemblyDefinition Resolve( AssemblyNameReference name, ReaderParameters parameters ) => Resolve( name );

		public void Dispose() => inner.Dispose();
	}
}

/// <summary>
/// Another thread modifies a hash set while a hotload refills it. The interference is made to land inside the refill every
/// time (an item's hash code, taken as the hotload adds it back, has the thread add to the set and waits for it), rather
/// than depending on the thread getting a core in the moments the refill takes.
/// </summary>
[TestClass]
[DoNotParallelize]
public class HashSetInterferenceTest : HotloadFixtureTestBase
{
	private static class InterferenceRoots
	{
		public static readonly HashSet<object> InitOnlyHashSet = new();
	}

	/// <summary>
	/// The set's first item. Its hash code, taken once the hotload has emptied the set and is adding it back (the set holds
	/// fewer than all its items), lets the other thread add to the set and waits until it has: the hotload must then see
	/// another thread's item when it adds the next one.
	/// </summary>
	private sealed class Interference
	{
		public static int Total;
		public static int Armed;
		public static ManualResetEventSlim Go;
		public static ManualResetEventSlim Done;

		public override int GetHashCode()
		{
			if ( Volatile.Read( ref Armed ) == 1 && InterferenceRoots.InitOnlyHashSet.Count < Total && Interlocked.Exchange( ref Armed, 0 ) == 1 )
			{
				Go.Set();
				Done.Wait( TimeSpan.FromSeconds( 30 ) );
			}

			return base.GetHashCode();
		}

		public override bool Equals( object obj ) => ReferenceEquals( this, obj );
	}

	/// <summary>
	/// Test erroring when a hash set is modified by other thread during a hotload.
	/// </summary>
	[TestMethod]
	public async Task HashSetInterference()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class HashSetInterference : IHotloadTestFixture;
			""" );

		var set = InterferenceRoots.InitOnlyHashSet;

		using var go = new ManualResetEventSlim();
		using var done = new ManualResetEventSlim();
		Interference.Go = go;
		Interference.Done = done;

		try
		{
			// The interfering item first, so the hotload adds others after it and sees the extra one
			const int itemCount = 1000;
			set.Add( new Interference() );
			for ( var i = 0; i < itemCount; i++ )
			{
				set.Add( i );
			}

			Interference.Total = set.Count;

			await fixture.BuildNewAsync();

			using var cts = new CancellationTokenSource();
			var interfered = false;

			var interferer = new Thread( () =>
			{
				try
				{
					go.Wait( cts.Token );
				}
				catch ( OperationCanceledException )
				{
					return;
				}

				// Interfere!
				set.Add( itemCount + 1 );
				interfered = true;
				done.Set();
			} );

			interferer.Start();

			HotloadResult result;

			try
			{
				Volatile.Write( ref Interference.Armed, 1 );
				result = await fixture.HotloadAsync( allowErrors: true, configure: x => WatchStatics( x, typeof( InterferenceRoots ) ) );
			}
			finally
			{
				Volatile.Write( ref Interference.Armed, 0 );
				cts.Cancel();
				interferer.Join();
			}

			Assert.IsTrue( interfered, "the other thread added to the set during the hotload's refill" );
			Assert.IsTrue( result.HasErrors );

			// Look for an error involving the interfered hash set

			Assert.IsNotNull( result.Errors.FirstOrDefault( x => x.Member?.Name == nameof( InterferenceRoots.InitOnlyHashSet ) ) );
		}
		finally
		{
			Interference.Go = null;
			Interference.Done = null;
			set.Clear();
			set.TrimExcess();
		}
	}
}
