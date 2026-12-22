using Sandbox.Platform;

namespace NetworkTests;

[TestClass]
public class MuteListTests
{
	static readonly SteamId Player = 76561197960287930;
	static readonly SteamId Other = 76561197960287931;

	static CookieContainer Open( BaseFileSystem fs )
	{
		var cookies = new CookieContainer( "social", true, fs );
		cookies.StopTimer();
		return cookies;
	}

	[TestMethod]
	public void VoiceAndChatAreMutedSeparatelyAndRemembered()
	{
		var fs = new MemoryFileSystem();
		var cookies = Open( fs );
		var voice = new MuteList( cookies, "voice.muted" );
		var chat = new MuteList( cookies, "chat.muted" );

		voice.Set( Player, true );
		chat.Set( Other, true );

		cookies = Open( fs );
		voice = new MuteList( cookies, "voice.muted" );
		chat = new MuteList( cookies, "chat.muted" );

		Assert.IsTrue( voice.Contains( Player ) );
		Assert.IsFalse( voice.Contains( Other ) );
		Assert.IsTrue( chat.Contains( Other ) );
		Assert.IsFalse( chat.Contains( Player ) );

		chat.Set( Other, false );
		Assert.IsFalse( new MuteList( Open( fs ), "chat.muted" ).Contains( Other ) );
	}
}
