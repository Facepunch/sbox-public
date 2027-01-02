using System.Reflection;

namespace FilesystemTests;

[TestClass]
[DoNotParallelize]
public class DedicatedServerTextureWatchTests
{
	[TestMethod]
	public void TextureHotloadWatchIsSkippedOnDedicatedServer()
	{
		var dedicatedProp = typeof( Application ).GetProperty( nameof( Application.IsDedicatedServer ), BindingFlags.Static | BindingFlags.Public );
		var watcherField = typeof( BaseFileSystem ).GetField( "watcher", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( dedicatedProp );
		Assert.IsNotNull( watcherField );

		var previousDedicated = Application.IsDedicatedServer;

		var mounted = new AggregateFileSystem();
		var child = new MemoryFileSystem();
		mounted.Mount( child );

		FileWatch clientWatch = null;

		try
		{
			dedicatedProp.SetValue( null, true );
			var serverWatch = GameInstance.SetupTextureHotloadWatch( mounted );

			Assert.IsNull( serverWatch, "Dedicated servers should not register a Texture.Hotload FileWatch." );
			Assert.IsNull( watcherField.GetValue( mounted ), "Dedicated servers should not allocate an underlying FileSystemWatcher/inotify instance." );
			Assert.AreEqual( 0, mounted.watchers.Count );

			dedicatedProp.SetValue( null, false );
			clientWatch = GameInstance.SetupTextureHotloadWatch( mounted );

			Assert.IsNotNull( clientWatch, "Non-dedicated processes should keep Texture.Hotload watching enabled." );
			Assert.IsNotNull( watcherField.GetValue( mounted ) );
			Assert.AreEqual( 1, mounted.watchers.Count );
		}
		finally
		{
			clientWatch?.Dispose();
			mounted.Dispose();
			child.Dispose();
			dedicatedProp.SetValue( null, previousDedicated );
		}
	}

	[TestMethod]
	public void TextureHotloadWatchHandlesNullFileSystem()
	{
		Assert.IsNull( GameInstance.SetupTextureHotloadWatch( null ) );
	}
}
