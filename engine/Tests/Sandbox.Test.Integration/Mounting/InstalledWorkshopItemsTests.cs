using Sandbox.Mounting;
using System.IO;

namespace MountingTests;

[TestClass]
public class InstalledWorkshopItemsTests
{
	[TestMethod]
	public void OnlyInstalledItemsFromTheRequestedAppAreVisible()
	{
		var root = System.IO.Directory.CreateTempSubdirectory();
		try
		{
			var install = root.CreateSubdirectory( "steamapps/common/Test" );
			var workshop = root.CreateSubdirectory( "steamapps/workshop" );
			var item = workshop.CreateSubdirectory( "content/4000/123" );
			File.WriteAllText( Path.Combine( item.FullName, "marker" ), "installed" );
			workshop.CreateSubdirectory( "content/4000/456" );
			var manifest = Path.Combine( workshop.FullName, "appworkshop_4000.acf" );
			var steam = new SteamIntegration();
			Assert.AreEqual( 0, steam.GetInstalledWorkshopItems( 4000, install.FullName ).Count );
			const string acf = """ "AppWorkshop" { "appid" "4000" "WorkshopItemsInstalled" { "123" { "size" "1" } "789" { "size" "2" } } } """;
			File.WriteAllText( manifest, acf );
			var items = steam.GetInstalledWorkshopItems( 4000, install.FullName );
			Assert.AreEqual( 1, items.Count );
			Assert.AreEqual( "installed", items[123].ReadAllText( "marker" ) );
			File.WriteAllText( manifest, acf.Replace( "4000", "5000" ) );
			Assert.AreEqual( 0, steam.GetInstalledWorkshopItems( 4000, install.FullName ).Count );
		}
		finally
		{
			root.Delete( true );
		}
	}
}
