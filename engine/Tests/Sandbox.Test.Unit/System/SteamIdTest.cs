using System;
using System.Collections.Generic;
using Sandbox.Network;

namespace SystemTests;

[TestClass]
public class SteamIdTest
{
	[TestMethod]
	public void EqualityAndHashingFollowTheId()
	{
		SteamId a = 76561197960279927UL;
		SteamId b = 76561197960279927L;
		SteamId c = 76561197960279928UL;

		Assert.IsTrue( a.Equals( b ) );
		Assert.IsTrue( a.Equals( (object)b ) );
		Assert.IsFalse( a.Equals( c ) );
		Assert.IsFalse( a.Equals( (object)76561197960279927UL ) );
		Assert.AreEqual( a.GetHashCode(), b.GetHashCode() );

		var set = new HashSet<SteamId> { a };
		Assert.IsTrue( set.Contains( b ) );
		Assert.IsFalse( set.Contains( c ) );
		Assert.AreEqual( HashCode.Combine( (SteamId?)a ), HashCode.Combine( (SteamId?)b ) );
	}

	[TestMethod]
	public void HashingDoesNotAllocate()
	{
		SteamId? id = 76561197960279927UL;
		var set = new HashSet<SteamId> { 1UL };
		_ = HashCode.Combine( id );
		_ = set.Contains( 1UL );

		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( var i = 0; i < 100; i++ )
		{
			_ = HashCode.Combine( id );
			_ = set.Contains( 1UL );
		}

		Assert.AreEqual( 0, GC.GetAllocatedBytesForCurrentThread() - before );
	}

	/// <summary>
	/// Streamer mode hides our own name from games the same way everywhere, but servers are still told the real one.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void PersonaNameIsAnonymousInStreamerMode()
	{
		var previousMode = Preferences.StreamerModeSetting;
		var previousSystem = Networking.System;
		var previousLocal = Connection.Local;

		try
		{
			Networking.System = null;
			Connection.Local = new LocalConnection( Guid.NewGuid() );

			Preferences.StreamerModeSetting = false;
			var realName = Sandbox.Utility.Steam.PersonaName;
			Assert.AreEqual( realName, Connection.Local.Name );

			Preferences.StreamerModeSetting = true;
			Assert.AreNotEqual( realName, Connection.Local.Name, "the connection's name is hidden" );
			Assert.AreEqual( Connection.Local.Name, Sandbox.Utility.Steam.PersonaName, "the persona name is hidden the same way" );
			Assert.AreEqual( realName, UserInfo.Local.Name, "servers are told the real name" );

			Preferences.StreamerModeSetting = false;
			Assert.AreEqual( realName, Sandbox.Utility.Steam.PersonaName, "the real name is back" );
		}
		finally
		{
			Preferences.StreamerModeSetting = previousMode;
			Connection.Local = previousLocal;
			Networking.System = previousSystem;
		}
	}
}
