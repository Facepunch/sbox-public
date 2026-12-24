using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ServicesTests;

[TestClass]
[DoNotParallelize]
public class AvatarTests
{
	readonly string original = Avatar.AvatarJson;

	[TestCleanup]
	public void Close()
	{
		Avatar.AvatarJson = original;
	}

	[TestMethod]
	public async Task OfflineSaveWinsOnReconnectAndRetriesAfterFailure()
	{
		Avatar.Save( "local" );

		Avatar.OnLogin( "remote", firstLogin: true );
		Assert.AreEqual( "local", Avatar.AvatarJson );

		await Avatar.SyncAsync( _ => Task.FromException( new Exception( "Offline" ) ) );
		string uploaded = null;
		await Avatar.SyncAsync( json => { uploaded = json; return Task.CompletedTask; } );
		Assert.AreEqual( "local", uploaded );

		Avatar.OnLogin( "stale", firstLogin: false );
		Assert.AreEqual( "local", Avatar.AvatarJson );
		Avatar.OnLogin( "remote", firstLogin: true );
		Assert.AreEqual( "remote", Avatar.AvatarJson );
	}

	[TestMethod]
	public async Task SaveDuringUploadWins()
	{
		var first = new TaskCompletionSource();
		var uploads = new List<string>();
		Task Upload( string json )
		{
			uploads.Add( json );
			return first.Task;
		}

		Avatar.Save( "first" );
		var sync = Avatar.SyncAsync( Upload );
		Avatar.Save( "second" );
		await Avatar.SyncAsync( Upload );
		Assert.AreEqual( 1, uploads.Count );
		first.SetResult();
		await sync;

		CollectionAssert.AreEqual( new[] { "first", "second" }, uploads );
		Assert.AreEqual( "second", Avatar.AvatarJson );
	}
}
