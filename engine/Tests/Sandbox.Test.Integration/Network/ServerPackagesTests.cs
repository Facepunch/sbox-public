using Sandbox.Tasks;
using System.Collections.Generic;
using System.Reflection;

namespace NetworkTests;

[TestClass, DoNotParallelize]
public class ServerPackagesTests
{
	static readonly FieldInfo Downloads = typeof( ServerPackages ).GetField( "Downloads", BindingFlags.Static | BindingFlags.NonPublic );

	/// <summary>
	/// Clearing server packages cancels pending installs.
	/// </summary>
	[TestMethod]
	public void ClearCancelsPendingInstalls()
	{
		var previous = ServerPackages.Current;
		var previousDownloads = Downloads.GetValue( null );

		try
		{
			var packages = new ServerPackages();
			((IDictionary<string, ServerPackages.PackageDownload>)Downloads.GetValue( null ))["test.pending"] = new() { IsDownloading = true };

			AsyncPump.RunSynchronously( async () =>
			{
				var install = ServerPackages.DownloadAndMount( "test.pending" ).AsTask();
				packages.Clear();
				Assert.IsNull( await install );
			} );
		}
		finally
		{
			Downloads.SetValue( null, previousDownloads );
			typeof( ServerPackages ).GetProperty( nameof( ServerPackages.Current ) ).SetValue( null, previous );
		}
	}
}
