using Facepunch.Steps;
using System.IO;

namespace CompilingTests;

/// <summary>
/// Confirm the release build replaces seeds only after every bundled project compiles.
/// </summary>
[TestClass]
public class AddonCachePublisherTest
{
	/// <summary>
	/// A failure or incomplete staging set preserves the old build. A complete one prunes only cache entries.
	/// </summary>
	[TestMethod]
	public void PublishOnlyCompleteBuild()
	{
		var game = Directory.CreateTempSubdirectory();
		try
		{
			var destination = game.CreateSubdirectory( AssemblyCacheLayout.ShippedDirectory );
			var key = "old." + new string( '0', 32 );
			var previous = AssemblyDiskCache.Write( destination.FullName, key, [0] );
			File.WriteAllText( Path.Combine( destination.FullName, "other.dll" ), "keep" );
			int serial = 0;
			bool Stage( string project, string staging )
			{
				var name = Path.GetFileName( Path.GetDirectoryName( project ) );
				AssemblyDiskCache.Write( staging, $"{name}.{new string( '1', 32 )}", [(byte)++serial] );
				return true;
			}

			Assert.IsFalse( AddonCachePublisher.Build( game.FullName, ( project, staging ) => Stage( project, staging ) && serial < 2 ) );
			Assert.IsTrue( File.Exists( Path.Combine( destination.FullName, previous ) ) );
			Assert.ThrowsException<InvalidDataException>( () => AddonCachePublisher.Build( game.FullName, ( _, _ ) => true ) );
			Assert.IsTrue( File.Exists( Path.Combine( destination.FullName, previous ) ) );

			// Three DLLs in total can still mean that one project produced no seed.
			Assert.ThrowsException<InvalidDataException>( () => AddonCachePublisher.Build( game.FullName, ( project, staging ) =>
			{
				if ( project == AssemblyCacheLayout.BundledProjects[1] ) return true;

				Stage( project, staging );
				if ( project == AssemblyCacheLayout.BundledProjects[0] )
					AssemblyDiskCache.Write( staging, "extra." + new string( '2', 32 ), [99] );

				return true;
			} ) );
			Assert.IsTrue( File.Exists( Path.Combine( destination.FullName, previous ) ) );

			Assert.ThrowsException<InvalidDataException>( () => AddonCachePublisher.Build( game.FullName, ( project, staging ) =>
			{
				Stage( project, staging );
				File.WriteAllBytes( Directory.GetFiles( staging, "*.sha256" ).First(), [] );
				return true;
			} ) );
			Assert.IsTrue( File.Exists( Path.Combine( destination.FullName, previous ) ) );

			var orphan = Path.Combine( destination.FullName, $"unused.{new string( '0', 32 )}.sha256" );
			File.WriteAllBytes( orphan, new byte[32] );
			Assert.IsTrue( AddonCachePublisher.Build( game.FullName, Stage ) );
			Assert.IsFalse( File.Exists( orphan ) );
			Assert.IsFalse( File.Exists( Path.Combine( destination.FullName, previous ) ) );
			Assert.IsFalse( File.Exists( Path.Combine( destination.FullName, Path.ChangeExtension( previous, ".sha256" ) ) ) );
			Assert.AreEqual( 3, destination.GetFiles( "*.sha256" ).Length );
			Assert.AreEqual( AssemblyCacheLayout.BundledProjects.Count, destination.GetFiles().Count( x => AssemblyCacheLayout.EntryName.IsMatch( x.Name ) ) );
			Assert.AreEqual( "keep", File.ReadAllText( Path.Combine( destination.FullName, "other.dll" ) ) );
		}
		finally
		{
			game.Delete( recursive: true );
		}
	}
}
