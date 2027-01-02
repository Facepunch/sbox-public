using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Mounting;
using ResourceLoader = Sandbox.Mounting.ResourceLoader;

namespace Mounting;

[TestClass]
public class MountIndexTests
{
	sealed class Loader : ResourceLoader
	{
		public int Loads;
		public bool WasShutdown;
		protected override object Load()
		{
			Interlocked.Increment( ref Loads );
			return new object();
		}
		protected override void Shutdown() => WasShutdown = true;
		protected override ResourceLoader ResolveChild( string name, out ResourceType type )
		{
			type = ResourceType.AnimationClip;
			return new Loader();
		}
	}

	sealed class TestMount( params string[] paths ) : BaseGameMount
	{
		public override string Ident => "index-test";
		public override string Title => "Index test";
		protected override void Initialize( InitializeContext context ) => IsInstalled = true;
		protected override Task Mount( MountContext context )
		{
			foreach ( var path in paths ) context.Add( ResourceType.Model, path, new Loader() );
			IsMounted = true;
			return Task.CompletedTask;
		}
	}

	static async Task<TestMount> Mount( params string[] paths )
	{
		var mount = new TestMount( paths );
		mount.InitializeInternal( null );
		await mount.MountInternal();
		return mount;
	}

	[TestMethod]
	public async Task FolderLookupPreservesCaseSeparatorsAndOrder()
	{
		var mount = await Mount( "/root", "Models/Props/a", "models//props/b", "MODELS/props/c",
			"Models/Other/d", "Audio/e", "audio/f", "モデル/a", "Models/Props/nested/g", "Models/Props/h", "Models/Props//i" );
		try
		{
			var root = mount.RootFolder;
			CollectionAssert.AreEqual( new[] { "Models", "Audio", "モデル" }, root.Folders.Select( x => x.Name ).ToArray() );
			Assert.AreEqual( "root", root.Files.Single().Name );
			var models = root.Folders[0];
			CollectionAssert.AreEqual( new[] { "Props", "Other" }, models.Folders.Select( x => x.Name ).ToArray() );
			var props = models.Folders[0];
			Assert.AreEqual( "Models/Props", props.Path );
			Assert.AreSame( models, props.Parent );
			Assert.AreEqual( 2, props.Depth );
			CollectionAssert.AreEqual( new[] { "a", "b", "c", "h", "i" }, props.Files.Select( x => x.Name ).ToArray() );
			Assert.IsTrue( props.Files.All( x => ReferenceEquals( x.Folder, props ) ) );
			Assert.AreEqual( 11, root.GetAllFilesRecursive().Count() );
			Assert.IsTrue( root.ContainsType( ResourceType.Model ) );
			Assert.IsFalse( root.ContainsType( ResourceType.Texture ) );

			// A subsequent build must not use a retained lookup of the publicly mutable lists.
			root.Folders.Clear();
			var rebuilt = ResourceFolder.BuildTree( mount.Resources );
			Assert.AreEqual( 11, rebuilt.GetAllFilesRecursive().Count() );
			Assert.AreEqual( 3, rebuilt.Folders.Count );
		}
		finally { mount.ShutdownInternal(); }
	}

	[TestMethod]
	public async Task ConcurrentTagAccessReturnsOneIndependentCaseInsensitiveSet()
	{
		var loader = new Loader();
		var sets = await Task.WhenAll( Enumerable.Range( 0, 32 ).Select( _ => Task.Run( () => loader.Tags ) ) );
		Assert.IsTrue( sets.All( x => ReferenceEquals( x, sets[0] ) ) );
		sets[0].Add( "Example" );
		Assert.IsTrue( loader.Tags.Contains( "example" ) );
		Assert.AreEqual( 0, new Loader().Tags.Count );
	}

	sealed class DependencyLoader : ResourceLoader
	{
		public DependencyLoader Dependency;
		public int Loads;
		public object Resolved;

		protected override object Load()
		{
			if ( ++Loads == 1 )
				Resolved = Dependency.GetOrCreate().GetAwaiter().GetResult();

			return new object();
		}
	}

	[TestMethod]
	public async Task CircularDependencyStopsAtTheActiveLoader()
	{
		var a = new DependencyLoader();
		var b = new DependencyLoader { Dependency = a };
		a.Dependency = b;

		var result = await a.GetOrCreate();
		Assert.IsNotNull( result );
		Assert.IsNull( b.Resolved );
		Assert.AreSame( await b.GetOrCreate(), a.Resolved );
		Assert.AreSame( result, await a.GetOrCreate() );
		Assert.AreEqual( 1, a.Loads );
		Assert.AreEqual( 1, b.Loads );
	}

	sealed class AsyncLoader : ResourceLoader
	{
		public readonly TaskCompletionSource<object> Result = new( TaskCreationOptions.RunContinuationsAsynchronously );
		public int Loads;
		protected override Task<object> LoadAsync()
		{
			Loads++;
			return Result.Task;
		}
	}

	/// <summary>An asynchronous load finishes on whichever thread it likes. Only a cached one is shared with who waits for it.</summary>
	[TestMethod, Timeout( 10000 )]
	[DataRow( true, 1 )]
	[DataRow( false, 2 )]
	public async Task AsynchronousLoadFinishesOnAnotherThread( bool cached, int loads )
	{
		var loader = new AsyncLoader();
		var first = await Task.Factory.StartNew( () => loader.GetOrCreate( cached ), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default );
		var second = loader.GetOrCreate();
		var value = new object();
		loader.Result.SetResult( value );

		Assert.AreSame( value, await first );
		Assert.AreSame( value, await second );
		Assert.AreSame( value, await loader.GetOrCreate() );
		Assert.AreEqual( loads, loader.Loads );
	}

	[TestMethod, Timeout( 10000 )]
	public async Task FailedLoadIsNotRetriedByEveryoneWaiting()
	{
		var loader = new AsyncLoader();
		var waiting = Enumerable.Range( 0, 10 ).Select( _ => loader.GetOrCreate() ).ToArray();
		loader.Result.SetException( new InvalidOperationException( "broken" ) );

		CollectionAssert.AreEqual( new object[10], await Task.WhenAll( waiting ) );
		Assert.AreEqual( 1, loader.Loads );
	}

	[TestMethod]
	public async Task ConcurrentFirstLoadsShareTheCacheAndCanBeInvalidated()
	{
		var mount = await Mount( "models/example" );
		try
		{
			var loader = (Loader)mount.Resources.Single();
			var values = await Task.WhenAll( Enumerable.Range( 0, 32 ).Select( _ => Task.Run( () => loader.GetOrCreate() ) ) );
			Assert.IsTrue( values.All( x => ReferenceEquals( x, values[0] ) ) );
			Assert.AreEqual( 1, loader.Loads );
			loader.InvalidateCachedResult( new object() );
			Assert.AreSame( values[0], await loader.GetOrCreate() );
			loader.InvalidateCachedResult( values[0] );
			Assert.AreNotSame( values[0], await loader.GetOrCreate() );
			Assert.AreEqual( 2, loader.Loads );
		}
		finally { mount.ShutdownInternal(); }
	}

	[TestMethod]
	public async Task ReplacedAndLateResourcesAreStillShutDown()
	{
		var mount = await Mount( "models/example" );
		try
		{
			var original = (Loader)mount.Resources.Single();
			var child = (Loader)mount.GetByPath( original.Path + "/idle.anim" );
			var replacement = new Loader();
			new MountContext( mount ).Add( ResourceType.Model, original.RelativePath, replacement );
			Assert.IsTrue( original.WasShutdown );
			Assert.IsTrue( child.WasShutdown );
			Assert.AreSame( replacement, mount.Resources.Single() );
			Assert.AreSame( replacement, mount.GetByPath( original.Path ) );
			mount.ShutdownInternal();
			Assert.IsTrue( replacement.WasShutdown );
			var late = new Loader();
			new MountContext( mount ).Add( ResourceType.Model, "late", late );
			Assert.IsTrue( late.WasShutdown );
			Assert.AreEqual( 0, mount.Resources.Count );
		}
		finally { mount.ShutdownInternal(); }
	}
}
