using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Loads installed addon folders as one host batch, each a set of script files, in the order given.
	/// Returns the item table and the filesystem the addons mounted into, to assert on before it's all torn down.
	/// </summary>
	private void LoadWorkshopAddons( (ulong Id, (string Path, string Source)[] Scripts)[] addons, Action<WorkshopItems, AggregateFileSystem> assert, string typeName = "addon" )
	{
		var previousSystem = Networking.System;
		var previousGame = Application.GameIdent;
		var mounted = new AggregateFileSystem();
		var folders = new Dictionary<ulong, string>();
		var meta = Json.Serialize( new WorkshopItemMetaData { TypeName = typeName, Meta = "{\"ParentPackage\":\"org.game\"}" } );

		foreach ( var (id, scripts) in addons )
		{
			var folder = folders[id] = Directory.CreateTempSubdirectory( "sbox-workshop-disable-" ).FullName;
			File.WriteAllText( Path.Combine( folder, "metadata.json" ), meta );
			foreach ( var (path, source) in scripts ) File.WriteAllText( Path.Combine( folder, path ), source );
		}

		var items = new WorkshopItems( ( id, token ) => WorkshopFileSystem.OpenInstalledAsync( id, folders[id], token ) );

		try
		{
			Networking.System = null;
			Application.GameIdent = "org.game";
			mounted.Mount( files );
			context.FileMount = mounted;

			if ( typeName == "addon" )
				AsyncPump.RunSynchronously( () => items.LoadAddonsAsync( addons.Select( x => new Storage.QueryItem { Id = x.Id } ).ToArray(), default ) );
			else
				foreach ( var (id, _) in addons ) AsyncPump.RunSynchronously( () => items.LoadAsync( id, typeName ) );

			assert( items, mounted );
		}
		finally
		{
			items.Clear();
			context.FileMount = files;
			mounted.Dispose();
			foreach ( var folder in folders.Values ) Directory.Delete( folder, true );
			Networking.System = previousSystem;
			Application.GameIdent = previousGame;
		}
	}

	/// <summary>
	/// One bad script takes its whole addon out - a syntax error, or a type nothing supplies - and leaves the others.
	/// </summary>
	[TestMethod]
	[DataRow( "public sealed class DisableBroken { public int = ; }" )]
	[DataRow( "public sealed class DisableBroken : DisableTypeNobodyHas {}" )]
	public void WorkshopAddons_ScriptError_DisablesWholeAddon( string brokenSource )
	{
		// Arrange
		(ulong, (string, string)[])[] addons =
		[
			(3101, [("disable_good.csx", "public sealed class DisableGoodType {}"), ("disable_bad.csx", brokenSource)]),
			(3102, [("disable_other.csx", "public sealed class DisableOtherType {}")]),
		];

		// Act
		LoadWorkshopAddons( addons, ( items, mounted ) =>
		{
			// Assert
			Assert.IsNull( Game.TypeLibrary.GetType( "DisableGoodType" ), "the broken addon's good script should be gone too" );
			Assert.IsNotNull( Game.TypeLibrary.GetType( "DisableOtherType" ) );
			Assert.IsFalse( items.StringTable.Entries.ContainsKey( "3101" ), "clients shouldn't be asked for a disabled addon" );
			Assert.IsTrue( items.StringTable.Entries.ContainsKey( "3102" ) );
			CollectionAssert.AreEqual( new ulong[] { 3102 }, items.GetMountedAddonIds() );
			Assert.IsFalse( mounted.FileExists( "disable_good.csx" ), "a disabled addon's files should be unmounted" );
			Assert.IsTrue( mounted.FileExists( "disable_other.csx" ) );
		} );
	}

	/// <summary>
	/// An addon whose code uses a broken one's types goes with it. One that needed neither stays.
	/// </summary>
	[TestMethod]
	public void WorkshopAddons_DependsOnDisabledAddon_IsDisabledToo()
	{
		// Arrange
		(ulong, (string, string)[])[] addons =
		[
			(3201, [("chain_base.csx", "public class ChainBaseType {}"), ("chain_bad.csx", "public sealed class ChainBroken { public int = ; }")]),
			(3202, [("chain_child.csx", "public sealed class ChainChildType : ChainBaseType {}")]),
			(3203, [("chain_alone.csx", "public sealed class ChainAloneType {}")]),
		];

		// Act
		LoadWorkshopAddons( addons, ( items, mounted ) =>
		{
			// Assert
			Assert.IsNull( Game.TypeLibrary.GetType( "ChainBaseType" ) );
			Assert.IsNull( Game.TypeLibrary.GetType( "ChainChildType" ) );
			Assert.IsNotNull( Game.TypeLibrary.GetType( "ChainAloneType" ) );
			CollectionAssert.AreEqual( new[] { "3203" }, items.StringTable.Entries.Keys.ToArray() );
			CollectionAssert.AreEqual( new ulong[] { 3203 }, items.GetMountedAddonIds() );
		} );
	}

	/// <summary>
	/// A broken addon that ships the same script path as a healthy one doesn't take the healthy one's copy with it.
	/// </summary>
	[TestMethod]
	public void WorkshopAddons_DisabledAddonSharesScriptPath_HealthyCopyIsKept()
	{
		// Arrange
		(ulong, (string, string)[])[] addons =
		[
			(3301, [("disable_shared.csx", "public sealed class SharedHealthyType {}")]),
			(3302, [("disable_shared.csx", "public sealed class SharedCoveringType {}"), ("shared_bad.csx", "public sealed class SharedBroken { public int = ; }")]),
		];

		// Act
		LoadWorkshopAddons( addons, ( items, mounted ) =>
		{
			// Assert
			Assert.IsNotNull( Game.TypeLibrary.GetType( "SharedHealthyType" ) );
			Assert.IsNull( Game.TypeLibrary.GetType( "SharedCoveringType" ) );
			StringAssert.Contains( Game.Resources.Get<ScriptResource>( "disable_shared.csx" ).Source, "SharedHealthyType", "the script resource should read the healthy copy" );
			CollectionAssert.AreEqual( new[] { "3301" }, items.StringTable.Entries.Keys.ToArray() );
			CollectionAssert.AreEqual( new ulong[] { 3301 }, items.GetMountedAddonIds() );
		} );
	}

	/// <summary>
	/// A broken addon is found before anything is published: none of its scripts run, and the others start once.
	/// </summary>
	[TestMethod]
	public void WorkshopAddons_ScriptError_NothingOfItRunsAndOthersStartOnce()
	{
		// Arrange
		(ulong, (string, string)[])[] addons =
		[
			(3401, [("once_good.csx", "[Global] int OnceBrokenStarts = 0; OnceBrokenStarts++;"), ("once_bad.csx", "public sealed class OnceBroken { public int = ; }")]),
			(3402, [("once_other.csx", "[Global] int OnceHealthyStarts = 0; OnceHealthyStarts++;")]),
		];

		// Act
		LoadWorkshopAddons( addons, ( items, mounted ) =>
		{
			// Assert
			Assert.AreEqual( 0, Game.Scripting.Globals.Get( "OnceBrokenStarts", 0 ) );
			Assert.AreEqual( 1, Game.Scripting.Globals.Get( "OnceHealthyStarts", 0 ) );
		} );
	}

	/// <summary>
	/// An addon whose script only fails when it starts stays loaded: only a script that won't compile disables it.
	/// </summary>
	[TestMethod]
	public void WorkshopAddons_ScriptThrowsAtStartup_AddonStaysLoaded()
	{
		// Arrange
		(ulong, (string, string)[])[] addons =
		[
			(3501, [("startup_type.csx", "public sealed class StartupThrowType {}"), ("startup_throw.csx", "throw new System.Exception( \"startup\" );")]),
		];

		// Act
		LoadWorkshopAddons( addons, ( items, mounted ) =>
		{
			// Assert
			Assert.IsNotNull( Game.TypeLibrary.GetType( "StartupThrowType" ) );
			CollectionAssert.AreEqual( new ulong[] { 3501 }, items.GetMountedAddonIds() );
		} );
	}

	/// <summary>
	/// Only addons are left out whole. A map with a bad script still loads, without that script.
	/// </summary>
	[TestMethod]
	public void WorkshopMap_ScriptError_MapStillLoads()
	{
		// Arrange
		(ulong, (string, string)[])[] maps =
		[
			(3601, [("map_good.csx", "public sealed class MapGoodType {}"), ("map_bad.csx", "public sealed class MapBroken { public int = ; }")]),
		];

		// Act
		LoadWorkshopAddons( maps, ( items, mounted ) =>
		{
			// Assert
			Assert.IsNotNull( items.Get( 3601 ), "the map should be loaded" );
			Assert.IsNotNull( Game.TypeLibrary.GetType( "MapGoodType" ) );
			Assert.IsTrue( mounted.FileExists( "map_good.csx" ) );
		}, typeName: "map" );
	}
}
