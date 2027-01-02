using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.SteamApi;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	[TestMethod]
	public void WorkshopStartupRecoversOnlyMissingDetailsFromFailedPages()
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-workshop-recovery-" ).FullName;
		try
		{
			var metadata = Json.Serialize( new WorkshopItemMetaData { Title = "Installed", TypeName = "addon", Meta = "{\"ParentPackage\":\"org.game\"}" } );
			File.WriteAllText( Path.Combine( folder, WorkshopItemMetaData.FileName ), metadata );
			var result = new Storage.QueryResult
			{
				Failed = true,
				FailedIds = [2, 3, 4, 5],
				Items = [
					new() { Id = 1 }, // Omitted on a successful page
					new() { Id = 2 },
					new() { Id = 3, Banned = true },
					new() { Id = 4 }, // Disabled
					new() { Id = 5 }, // Updating
					new() { Id = 6, Title = "Online", Tags = ["addon", "target_ident:org.game"], Metadata = metadata }
				]
			};
			Task<Storage.InstallInfo[]> ReadInstall( ulong[] ids, CancellationToken token )
			{
				CollectionAssert.AreEqual( new ulong[] { 2, 5 }, ids );
				return Task.FromResult<Storage.InstallInfo[]>( [
					new() { PublishedFileId = 2, State = Storage.ItemState.Installed, InstallFolder = folder },
					new() { PublishedFileId = 5, State = Storage.ItemState.Installed | Storage.ItemState.Downloading, InstallFolder = folder }
				] );
			}

			AsyncPump.RunSynchronously( async () =>
			{
				var addons = await WorkshopAddons.SelectAddonsAsync( result, "org.game", ( id, _ ) => id != 4, ReadInstall, default );
				Assert.AreEqual( 2, addons.Length );
				Assert.AreEqual( 2UL, addons[0].Id );
				Assert.AreEqual( "Installed", addons[0].Title );
				Assert.AreEqual( 6UL, addons[1].Id );
				Assert.IsNull( addons[1].InstalledAddonFolder );
				using var mount = await WorkshopFileSystem.OpenAddonAsync( addons[0], new Storage.AddonDownloads(), default );
				Assert.IsTrue( WorkshopAddons.IsAddonMetadataForGame( mount.Metadata, "org.game" ) );

				var other = await WorkshopAddons.SelectAddonsAsync( result, "org.other", ( id, _ ) => id != 4, ReadInstall, default );
				Assert.AreEqual( 0, other.Length );

				var defaults = await WorkshopAddons.SelectAddonsAsync( result, "org.other", ( id, own ) => id != 4 && own, ReadInstall, default, ["org.game"] );
				Assert.AreEqual( 0, defaults.Length );

				var enabled = await WorkshopAddons.SelectAddonsAsync( result, "org.other", ( id, _ ) => id != 4, ReadInstall, default, ["org.game"] );
				Assert.AreEqual( 2, enabled.Length );
				Assert.AreEqual( 2UL, enabled[0].Id );
				Assert.AreEqual( 6UL, enabled[1].Id );
			} );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	public void WorkshopNetworkCompatibilityListIsAcceptedWithoutLocalPackage()
	{
		WorkshopAddons.CompatibleTargetsTable.SetJson( "targets", new[] { "org.game" } );

		try
		{
			var published = WorkshopAddons.GetNetworkCompatibleTargets();
			CollectionAssert.AreEqual( new[] { "org.game" }, published );

			var metadata = new WorkshopItemMetaData { TypeName = "addon", Meta = "{\"ParentPackage\":\"org.game\"}" };
			var item = new Storage.QueryItem { Id = 6, Tags = ["addon", "target_ident:org.game"] };
			Assert.IsTrue( WorkshopAddons.IsAddonMetadataForGame( metadata, "org.other", published, item ) );
		}
		finally
		{
			WorkshopAddons.CompatibleTargetsTable.Reset();
		}
	}

	[TestMethod]
	public void WorkshopStartupBatchesFailedSubscriptionPages()
	{
		var result = new Storage.QueryResult { Failed = true, FailedIds = [] };
		for ( ulong id = 1; id <= 65; ++id )
		{
			result.FailedIds.Add( id );
			result.Items.Add( new() { Id = id } );
		}

		var sizes = new List<int>();
		AsyncPump.RunSynchronously( async () =>
		{
			await WorkshopAddons.SelectAddonsAsync( result, "org.game", ( _, _ ) => true, ( ids, token ) =>
			{
				sizes.Add( ids.Length );
				return Task.FromResult( new Storage.InstallInfo[ids.Length] );
			}, default );
		} );
		CollectionAssert.AreEqual( new[] { 32, 32, 1 }, sizes );
	}

	[TestMethod]
	public void WorkshopClientCanUseAnInstalledHostRevisionEvenWhenSteamHasAnUpdate()
	{
		var item = new Storage.InstallInfo
		{
			State = Storage.ItemState.Installed | Storage.ItemState.NeedsUpdate,
			InstallFolder = "installed",
			Timestamp = 123
		};
		Assert.IsTrue( item.MatchesHost( 123 ) );
		Assert.IsFalse( item.MatchesHost( 124 ) );
		Assert.IsFalse( item.MatchesHost( null ) );
		item.State |= Storage.ItemState.Downloading;
		Assert.IsFalse( item.MatchesHost( 123 ) );
		item.State = Storage.ItemState.Installed;
		item.Timestamp = 0;
		Assert.IsFalse( item.MatchesHost( 0 ) );
	}

	[TestMethod]
	public void WorkshopAddonDownloadFailuresAreScopedToOneBatch()
	{
		var downloads = new Storage.AddonDownloads();
		downloads.Record( Storage.Explain( Result.Fail ) );
		Assert.IsFalse( downloads.LocalOnly );

		downloads.Record( null );
		downloads.Record( Storage.Explain( Result.NoConnection ) );
		downloads.Record( Storage.Explain( Result.FileNotFound ) );
		downloads.Record( Storage.Explain( Result.AccessDenied ) );
		Assert.IsFalse( downloads.LocalOnly );

		downloads.Record( Storage.Explain( Result.Timeout ) );
		Assert.IsTrue( downloads.LocalOnly );
		Assert.IsFalse( new Storage.AddonDownloads().LocalOnly );
	}

	[TestMethod]
	public void WorkshopAddonFallbackUsesOnlyAvailableFiles()
	{
		var item = new Storage.InstallInfo { InstallFolder = "installed", State = Storage.ItemState.DownloadPending };
		Assert.IsNull( Storage.AddonDownloads.LocalFolder( item ) );
		item.State |= Storage.ItemState.Installed;
		Assert.AreEqual( "installed", Storage.AddonDownloads.LocalFolder( item ) );
		item.State |= Storage.ItemState.Downloading;
		Assert.IsNull( Storage.AddonDownloads.LocalFolder( item ) );
	}

	[TestMethod]
	public void PreparedAddonUsesTheMountedSourceWhenItChanges()
	{
		var folder = CreateWorkshopContent( "addon" );
		try
		{
			const string path = "lookahead.csx";
			File.WriteAllText( Path.Combine( folder, path ), "class PredictedAddonType {}" );
			using var cancellation = new CancellationTokenSource();
			var preparation = Game.Scripting.PrepareInstalledAddonAsync( folder, cancellation.Token );
			Assert.IsNotNull( preparation.GetAwaiter().GetResult() );
			Assert.IsNull( Game.TypeLibrary.GetType( "PredictedAddonType" ) );

			files.WriteAllText( path, "[Global] int AddonStarts = 0; AddonStarts++; class MountedAddonType {}" );
			AsyncPump.RunSynchronously( () => ResourceLoader.LoadAllGameResourceAsync( files, new() { ScriptPreparation = preparation } ) );
			Assert.IsNull( Game.TypeLibrary.GetType( "PredictedAddonType" ) );
			Assert.IsNotNull( Game.TypeLibrary.GetType( "MountedAddonType" ) );
			Assert.AreEqual( 1, Game.Scripting.Globals.Get<int>( "AddonStarts" ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Package downloads and network requirements share one installed item until the final owner releases it.
	/// </summary>
	[TestMethod]
	public void WorkshopMountsSharePackageFilesUntilLastRelease()
	{
		var folder = CreateWorkshopContent( "addon" );
		WorkshopFileSystem first = null;
		BaseFileSystem packageFiles = null;
		try
		{
			AsyncPump.RunSynchronously( async () =>
			{
				first = await WorkshopFileSystem.OpenInstalledAsync( 4321, folder, default );
				var package = new RemotePackage { Org = new Package.Organization { Ident = "test" }, Ident = "workshop-addon", TypeName = "addon", Version = new PackageRevision { Meta = "{\"WorkshopId\":4321}" } };
				packageFiles = await package.Download();
			} );

			Assert.IsInstanceOfType<WorkshopFileSystem>( packageFiles );
			Assert.IsTrue( packageFiles.FileExists( "content.txt" ) );
			Assert.IsFalse( packageFiles.FileExists( ".bin/unsafe.dll" ) );
			first.Dispose();
			Assert.IsTrue( WorkshopFileSystem.IsInUse( 4321 ) );
			Assert.AreEqual( "content", packageFiles.ReadAllText( "content.txt" ) );
			packageFiles.Dispose();
			Assert.IsFalse( WorkshopFileSystem.IsInUse( 4321 ) );
		}
		finally
		{
			first?.Dispose();
			packageFiles?.Dispose();
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Loading a map registers its item ID in the Workshop table.
	/// </summary>
	[TestMethod]
	public void WorkshopMapUsesItemTable()
	{
		var folder = CreateWorkshopContent( "map" );
		var previousItems = WorkshopItems.Current;
		var previousSystem = Networking.System;
		var mounted = new AggregateFileSystem();
		var items = new WorkshopItems( ( id, token ) => WorkshopFileSystem.OpenInstalledAsync( id, folder, token ) );
		try
		{
			Networking.System = null;
			WorkshopItems.Current = items;
			context.FileMount = mounted;
			AsyncPump.RunSynchronously( async () =>
			{
				Assert.IsNotNull( await items.LoadAsync( 4321, "map" ) );
				Assert.IsNotNull( items.Get( 4321 ) );
				Assert.AreEqual( "map", items.StringTable.Entries["4321"].Read<WorkshopItems.ItemInfo>().TypeName );
				items.RemoveRequirement( 4321 );
				Assert.AreEqual( 0, items.StringTable.Entries.Count );
			} );
		}
		finally
		{
			items.Clear();
			context.FileMount = files;
			mounted.Dispose();
			WorkshopItems.Current = previousItems;
			Networking.System = previousSystem;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A map published before items shipped a metadata.json is known by its Steam metadata, and loads as a map. With
	/// neither it's still turned down.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void WorkshopMapWithoutMetadataFileUsesSteamMetadata( bool hasSteamMetadata )
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-workshop-old-map-" ).FullName;
		File.WriteAllText( Path.Combine( folder, "content.txt" ), "old map" );
		var steamMetadata = hasSteamMetadata
			? Json.Serialize( new WorkshopItemMetaData { Title = "Old map", PackageIdent = "test.old-map", TypeName = "map", Meta = "{\"PrimaryAsset\":\"maps/old.vmap\"}", ApiVersion = 1 } )
			: null;
		var previousItems = WorkshopItems.Current;
		var previousSystem = Networking.System;
		var mounted = new AggregateFileSystem();
		var items = new WorkshopItems( ( id, token ) => WorkshopFileSystem.OpenInstalledAsync( id, folder, token, itemMetadata: steamMetadata ) );
		try
		{
			Networking.System = null;
			WorkshopItems.Current = items;
			context.FileMount = mounted;
			WorkshopFileSystem content = null;
			AsyncPump.RunSynchronously( async () => content = await items.LoadAsync( 4322, "map" ) );

			Assert.AreEqual( hasSteamMetadata, content is not null );
			if ( hasSteamMetadata )
			{
				Assert.AreEqual( "Old map", content.Title );
				Assert.AreEqual( "{\"PrimaryAsset\":\"maps/old.vmap\"}", content.Metadata.Value.Meta );
				Assert.AreEqual( "old map", mounted.ReadAllText( "content.txt" ) );
			}
		}
		finally
		{
			items.Clear();
			context.FileMount = files;
			mounted.Dispose();
			WorkshopItems.Current = previousItems;
			Networking.System = previousSystem;
			Directory.Delete( folder, true );
		}
	}

	private static string CreateWorkshopContent( string type )
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-workshop-item-" ).FullName;
		File.WriteAllText( Path.Combine( folder, "metadata.json" ), Json.Serialize( new WorkshopItemMetaData { Title = "Test content", TypeName = type, Meta = "{}" } ) );
		File.WriteAllText( Path.Combine( folder, "content.txt" ), "content" );
		Directory.CreateDirectory( Path.Combine( folder, ".bin" ) );
		File.WriteAllText( Path.Combine( folder, ".bin", "unsafe.dll" ), "not an assembly" );
		return folder;
	}

	/// <summary>
	/// Workshop addons own their network requirements, defer client resources, and release their files on reset.
	/// </summary>
	[TestMethod]
	[DataRow( true, false, false )]
	[DataRow( false, false, false )]
	[DataRow( false, true, false )]
	[DataRow( false, true, true )]
	public void WorkshopAddonLoadsWithoutPackage( bool host, bool migrate, bool inFlight )
	{
		var previousSystem = Networking.System;
		var previousGame = Application.GameIdent;
		var mounted = new AggregateFileSystem();
		var folder = Directory.CreateTempSubdirectory( "sbox-workshop-addon-" ).FullName;
		WorkshopFileSystem mount = null;
		int downloads = 0;
		var resume = new TaskCompletionSource();
		var addons = new WorkshopItems( async ( id, token ) =>
		{
			downloads++;
			if ( inFlight ) await resume.Task;
			mount = await WorkshopFileSystem.OpenInstalledAsync( id, folder, token );
			return mount;
		} );

		try
		{
			Networking.System = null;
			Application.GameIdent = "org.game";
			var scripts = new StringTable( "Scripts", true );
			Game.Scripting.InitializeNetworking( scripts, isClient: false );
			File.WriteAllText( Path.Combine( folder, "metadata.json" ), Json.Serialize( new WorkshopItemMetaData
			{
				TypeName = "addon",
				Meta = "{\"ParentPackage\":\"org.game\"}"
			} ) );
			File.WriteAllText( Path.Combine( folder, "direct-addon.csx" ), "[Global] int WorkshopStarts = 0; WorkshopStarts++; class WorkshopMarker {}" );
			File.WriteAllText( Path.Combine( folder, "content.txt" ), "addon" );
			File.WriteAllText( Path.Combine( folder, "ignored.dll" ), "not an assembly" );
			files.WriteAllText( "content.txt", "game" );
			mounted.Mount( files );
			context.FileMount = mounted;

			AsyncPump.RunSynchronously( async () =>
			{
				if ( host )
				{
					Assert.IsNotNull( await addons.LoadAsync( 1234, "addon" ) );
					Assert.IsNotNull( await addons.LoadAsync( 1234, "addon" ) );
				}
				else if ( inFlight )
				{
					addons.StringTable.Set( "1234", new WorkshopItems.ItemInfo { Id = 1234, TypeName = "addon", ResourcesReady = true, Version = 123 } );
					var install = addons.InstallAllAsync();
					var promotion = addons.OnBecameHost();
					Assert.IsFalse( addons.StringTable.Entries["1234"].Read<WorkshopItems.ItemInfo>().ResourcesReady );
					resume.SetResult();
					Assert.IsTrue( await install );
					await promotion;
					Assert.AreEqual( mount.Version, addons.StringTable.Entries["1234"].Read<WorkshopItems.ItemInfo>().Version );
				}
				else
				{
					addons.StringTable.Set( "1234", new WorkshopItems.ItemInfo { Id = 1234, TypeName = "addon" } );
					Assert.IsTrue( await addons.InstallAllAsync() );
					Assert.IsTrue( addons.HasPending );
					await addons.LoadResourcesAsync();
					Assert.AreEqual( 0, scripts.Entries.Count, "Mounting must not execute scripts before the host is ready." );

					if ( migrate )
						await addons.OnBecameHost();
					else
						addons.StringTable.Set( "1234", new WorkshopItems.ItemInfo { Id = 1234, TypeName = "addon", ResourcesReady = true } );
					await addons.LoadResourcesAsync();
					Assert.IsTrue( await addons.InstallAllAsync() );
					await addons.LoadResourcesAsync();
				}

				var requirement = addons.StringTable.Entries["1234"].Read<WorkshopItems.ItemInfo>();
				Assert.AreEqual( 1234UL, requirement.Id );
				Assert.IsTrue( requirement.ResourcesReady );
				Assert.IsFalse( addons.HasPending );
				Assert.IsFalse( addons.HasFailures );

				// A live requirement can carry the previous host's revision at handoff.
				requirement.Version = mount.Version + 1;
				addons.StringTable.Set( "1234", requirement );
				await addons.OnBecameHost();
				Assert.AreEqual( mount.Version, addons.StringTable.Entries["1234"].Read<WorkshopItems.ItemInfo>().Version );
				Assert.IsTrue( scripts.Entries.ContainsKey( "direct-addon.csx" ) );
			} );

			Assert.AreEqual( 1, downloads );
			Assert.AreEqual( 1, Game.Scripting.Globals.Get<int>( "WorkshopStarts" ) );
			Assert.IsTrue( WorkshopFileSystem.IsInUse( 1234 ) );
			Assert.IsFalse( mount.FileExists( "metadata.json" ) );
			Assert.IsFalse( mount.FileExists( "ignored.dll" ) );
			Assert.AreEqual( "addon", mounted.ReadAllText( "content.txt" ) );
			addons.Clear();
			Assert.IsFalse( WorkshopFileSystem.IsInUse( 1234 ) );
			Assert.IsFalse( mount.IsValid );
			Assert.AreEqual( "game", mounted.ReadAllText( "content.txt" ) );
		}
		finally
		{
			addons.Clear();
			context.FileMount = files;
			mounted.Dispose();
			Directory.Delete( folder, true );
			Networking.System = previousSystem;
			Application.GameIdent = previousGame;
		}
	}

	/// <summary>
	/// Failed host downloads are not required by clients, and clearing a session cancels its pending downloads.
	/// </summary>
	[TestMethod]
	public void WorkshopAddonFailureAndCancellationReleaseRequirements()
	{
		var addons = new WorkshopItems( ( id, token ) => Task.FromException<WorkshopFileSystem>( new IOException( "Unavailable addon" ) ) );
		var pending = new WorkshopItems( async ( id, token ) =>
		{
			await Task.Delay( Timeout.Infinite, token );
			return null;
		} );

		try
		{
			AsyncPump.RunSynchronously( async () =>
			{
				Assert.IsNull( await addons.LoadAsync( 1234, "addon" ) );
				Assert.AreEqual( 0, addons.StringTable.Entries.Count );

				addons.StringTable.Set( "1234", new WorkshopItems.ItemInfo { Id = 1234, TypeName = "addon", ResourcesReady = true } );
				Assert.IsFalse( await addons.InstallAllAsync() );
				Assert.IsTrue( addons.HasFailures );

				var loading = pending.LoadAsync( 5678, "addon" );
				Assert.IsTrue( pending.HasPending );
				pending.Clear();
				try
				{
					await loading.WaitAsync( TimeSpan.FromSeconds( 5 ) );
					Assert.Fail( "Clearing the addons must cancel their pending downloads." );
				}
				catch ( OperationCanceledException )
				{
					Assert.IsTrue( loading.IsCanceled );
				}
				Assert.AreEqual( 0, pending.StringTable.Entries.Count );
				Assert.IsFalse( pending.HasPending );
			} );
		}
		finally
		{
			addons.Clear();
			pending.Clear();
		}
	}

	/// <summary>
	/// Later mounts can use asset types declared by scripts in the same batch.
	/// </summary>
	[TestMethod]
	public void WorkshopBatchLoadsNewlyDeclaredAssetType()
	{
		const string path = "tests/batch.workshopwidget";
		files.WriteAllText( "types.csx", """
			using Sandbox;
			[AssetType( Extension = "workshopwidget" )]
			public sealed class WorkshopWidget : GameResource {}
			""" );

		var content = new MemoryFileSystem();
		try
		{
			content.WriteAllBytes( path + "_c", EngineFileSystem.CoreContent.ReadAllBytes( "surfaces/default.surface_c" ).ToArray() );
			AsyncPump.RunSynchronously( () => ResourceLoader.LoadAllGameResourceAsync(
				[new ResourceLoader.ResourceMount( files ), new ResourceLoader.ResourceMount( content )] ) );

			Assert.AreEqual( path, Game.Resources.LookupPath( path.FastHash64() ) );
			Assert.IsTrue( ResourceLibrary.TryGet<GameResource>( path, out var loaded ) );
			Assert.AreEqual( "WorkshopWidget", loaded.GetType().Name );
			Assert.IsFalse( loaded.IsPromise );
		}
		finally
		{
			content.Dispose();
		}
	}

	/// <summary>
	/// A file-local rejection walks back overrides until a lower-priority mount supplies valid source.
	/// </summary>
	[TestMethod]
	public void WorkshopBatchRestoresShadowedScript()
	{
		const string path = "shared.csx";
		files.WriteAllText( path, "[Global] string BatchWinner = \"first\";" );
		var second = new MemoryFileSystem();
		var third = new MemoryFileSystem();
		try
		{
			second.WriteAllText( path, "class BrokenMiddle { public int = ; }" );
			third.WriteAllText( path, "class BrokenLast { public int = ; }" );

			AsyncPump.RunSynchronously( () => ResourceLoader.LoadAllGameResourceAsync(
				[new ResourceLoader.ResourceMount( files ), new ResourceLoader.ResourceMount( second ), new ResourceLoader.ResourceMount( third )] ) );

			Assert.AreEqual( "first", Game.Scripting.Globals.Get<string>( "BatchWinner" ) );
		}
		finally
		{
			second.Dispose();
			third.Dispose();
		}
	}

	/// <summary>
	/// Loading multiple startup addons mounts them all first, crystallizes one CLR assembly once,
	/// preserves later-addon file overrides, and resolves cross-addon inheritance regardless of order.
	/// </summary>
	[TestMethod]
	public void WorkshopAddonsBatchCrystallizesClrOnceAndResolvesCrossAddonTypes()
	{
		var previousSystem = Networking.System;
		var previousGame = Application.GameIdent;
		var mounted = new AggregateFileSystem();
		var folder1 = Directory.CreateTempSubdirectory( "sbox-workshop-batch1-" ).FullName;
		var folder2 = Directory.CreateTempSubdirectory( "sbox-workshop-batch2-" ).FullName;
		var folder3 = Directory.CreateTempSubdirectory( "sbox-workshop-batch3-" ).FullName;
		var folders = new Dictionary<ulong, string> { [2001] = folder1, [2002] = folder2, [2003] = folder3 };
		var missingFont = Path.Combine( folder2, "fonts", "removed.ttf" );
		var addons = new WorkshopItems( async ( id, token ) =>
		{
			var mount = await WorkshopFileSystem.OpenInstalledAsync( id, folders[id], token );
			if ( id == 2002 )
			{
				// The mount still lists the font when finalization tries to read it.
				File.Delete( missingFont );
			}

			return mount;
		} );

		try
		{
			Networking.System = null;
			Application.GameIdent = "org.game";
			var scripts = new StringTable( "Scripts", true );
			Game.Scripting.InitializeNetworking( scripts, isClient: false );

			var meta = Json.Serialize( new WorkshopItemMetaData { TypeName = "addon", Meta = "{\"ParentPackage\":\"org.game\"}" } );
			foreach ( var folder in folders.Values )
			{
				File.WriteAllText( Path.Combine( folder, "metadata.json" ), meta );
			}

			Directory.CreateDirectory( Path.GetDirectoryName( missingFont ) );
			File.WriteAllText( missingFont, "removed after mounting" );

			// Addon 1 references BaseAddonComponent declared in Addon 2, and defines a shared file overridden by Addon 3.
			File.WriteAllText( Path.Combine( folder1, "derived.csx" ), "using Sandbox; public sealed class DerivedAddonComponent : BaseAddonComponent { public int Extra => BaseValue + 1; }" );
			File.WriteAllText( Path.Combine( folder1, "shared.csx" ), "[Global] string BatchOverrideWinner = \"addon1\";" );
			File.WriteAllText( Path.Combine( folder2, "base.csx" ), "using Sandbox; public class BaseAddonComponent : Component { public int BaseValue => 41; }" );
			File.WriteAllText( Path.Combine( folder3, "shared.csx" ), "[Global] string BatchOverrideWinner = \"addon3\";" );
			File.WriteAllText( Path.Combine( folder3, "third.csx" ), "using Sandbox; public sealed class AddonThreeComponent : Component {}" );

			mounted.Mount( files );
			context.FileMount = mounted;

			int assemblyPublications = 0;
			int hotloadSwaps = 0;
			var innerReplace = context.ReplaceScriptAssembly;
			context.ReplaceScriptAssembly = ( prev, incoming ) =>
			{
				if ( incoming is not null ) assemblyPublications++;
				if ( prev.Length > 0 && incoming is not null )
				{
					hotloadSwaps++;
				}
				return innerReplace( prev, incoming );
			};

			AsyncPump.RunSynchronously( () => addons.LoadAddonsAsync(
				[new Storage.QueryItem { Id = 2001 }, new Storage.QueryItem { Id = 2002 }, new Storage.QueryItem { Id = 2003 }], default ) );

			Assert.AreEqual( 1, assemblyPublications, "All startup addons should crystallize into one CLR assembly." );
			Assert.AreEqual( 0, hotloadSwaps, "Initial batched addon startup should not trigger hotload swaps." );

			var baseType = Game.TypeLibrary.GetType( "BaseAddonComponent" );
			var derivedType = Game.TypeLibrary.GetType( "DerivedAddonComponent" );
			var thirdType = Game.TypeLibrary.GetType( "AddonThreeComponent" );
			Assert.IsNotNull( baseType );
			Assert.IsNotNull( derivedType );
			Assert.IsNotNull( thirdType );
			Assert.AreSame( baseType.TargetType.Assembly, derivedType.TargetType.Assembly );
			Assert.AreSame( baseType.TargetType.Assembly, thirdType.TargetType.Assembly );
			Assert.AreEqual( baseType.TargetType, derivedType.TargetType.BaseType );
			Assert.AreEqual( "addon3", Game.Scripting.Globals.Get<string>( "BatchOverrideWinner" ) );

			foreach ( var id in folders.Keys )
			{
				var info = addons.StringTable.Entries[id.ToString()].Read<WorkshopItems.ItemInfo>();
				Assert.IsTrue( info.ResourcesReady );
			}
			Assert.IsFalse( addons.HasPending );
			Assert.IsFalse( addons.HasFailures );
		}
		finally
		{
			addons.Clear();
			context.FileMount = files;
			mounted.Dispose();
			foreach ( var folder in folders.Values ) Directory.Delete( folder, true );
			Networking.System = previousSystem;
			Application.GameIdent = previousGame;
		}
	}

	/// <summary>
	/// A failed mount in a startup addon batch does not prevent sibling addons from loading together,
	/// and cancelling the batch rolls back uncommitted requirements.
	/// </summary>
	[TestMethod]
	public void WorkshopAddonsBatchIsolatesFailureAndRollsBackOnCancellation()
	{
		var previousSystem = Networking.System;
		var previousGame = Application.GameIdent;
		var mounted = new AggregateFileSystem();
		var folder1 = Directory.CreateTempSubdirectory( "sbox-workshop-iso1-" ).FullName;
		var folder3 = Directory.CreateTempSubdirectory( "sbox-workshop-iso3-" ).FullName;
		var meta = Json.Serialize( new WorkshopItemMetaData { TypeName = "addon", Meta = "{\"ParentPackage\":\"org.game\"}" } );
		File.WriteAllText( Path.Combine( folder1, "metadata.json" ), meta );
		File.WriteAllText( Path.Combine( folder1, "iso1.csx" ), "public sealed class IsoOneType {}" );
		File.WriteAllText( Path.Combine( folder3, "metadata.json" ), meta );
		File.WriteAllText( Path.Combine( folder3, "iso3.csx" ), "public sealed class IsoThreeType {}" );

		var addons = new WorkshopItems( ( id, token ) => id switch
		{
			2101 => WorkshopFileSystem.OpenInstalledAsync( id, folder1, token ),
			2102 => Task.FromException<WorkshopFileSystem>( new IOException( "Unavailable addon" ) ),
			2103 => WorkshopFileSystem.OpenInstalledAsync( id, folder3, token ),
			_ => throw new InvalidOperationException()
		} );

		var cancelGate = new TaskCompletionSource<WorkshopFileSystem>( TaskCreationOptions.RunContinuationsAsynchronously );
		var cancellingAddons = new WorkshopItems( ( id, token ) => id switch
		{
			2201 => WorkshopFileSystem.OpenInstalledAsync( id, folder1, token ),
			2202 => cancelGate.Task,
			_ => throw new InvalidOperationException()
		} );

		try
		{
			Networking.System = null;
			Application.GameIdent = "org.game";
			mounted.Mount( files );
			context.FileMount = mounted;

			AsyncPump.RunSynchronously( async () =>
			{
				await addons.LoadAddonsAsync(
					[new Storage.QueryItem { Id = 2101 }, new Storage.QueryItem { Id = 2102 }, new Storage.QueryItem { Id = 2103 }], default );

				Assert.IsNotNull( Game.TypeLibrary.GetType( "IsoOneType" ) );
				Assert.IsNotNull( Game.TypeLibrary.GetType( "IsoThreeType" ) );
				Assert.IsTrue( addons.StringTable.Entries.ContainsKey( "2101" ) );
				Assert.IsFalse( addons.StringTable.Entries.ContainsKey( "2102" ) );
				Assert.IsTrue( addons.StringTable.Entries.ContainsKey( "2103" ) );

				using var cts = new CancellationTokenSource();
				var previousTitle = LoadingScreen.Title;
				cts.CancelAfter( TimeSpan.FromSeconds( 10 ) );
				var loading = cancellingAddons.LoadAddonsAsync(
					[new Storage.QueryItem { Id = 2201 }, new Storage.QueryItem { Id = 2202, Title = "Test addon" }], cts.Token, startup: true );
				while ( !cancellingAddons.StringTable.Entries.ContainsKey( "2202" ) ) await Task.Delay( 5, cts.Token );
				StringAssert.Contains( LoadingScreen.Title, "2 of 2" );
				StringAssert.Contains( LoadingScreen.Title, "Test addon" );
				Assert.IsFalse( cancellingAddons.StringTable.Entries["2201"].Read<WorkshopItems.ItemInfo>().ResourcesReady );

				cts.Cancel();
				await AssertWorkshopRequestCancelled( loading );
				Assert.AreEqual( previousTitle, LoadingScreen.Title );
				Assert.AreEqual( 0, cancellingAddons.StringTable.Entries.Count );
			} );
		}
		finally
		{
			addons.Clear();
			cancellingAddons.Clear();
			context.FileMount = files;
			mounted.Dispose();
			Directory.Delete( folder1, true );
			Directory.Delete( folder3, true );
			Networking.System = previousSystem;
			Application.GameIdent = previousGame;
		}
	}
}
