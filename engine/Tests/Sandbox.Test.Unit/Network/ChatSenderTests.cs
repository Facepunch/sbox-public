using System;
using Sandbox.Network;
using Sandbox.Platform;
using System.Reflection;

namespace NetworkTests;

// Chat broadcasts are host to client only, a peer must not be able to speak as anyone
[TestClass]
[DoNotParallelize]
public class ChatSenderTests
{
	sealed class HostConnection( Guid id ) : MockConnection( id )
	{
		public override bool IsHost => true;
	}

	static int Deliver( Connection source )
	{
		var received = 0;
		void Count( ChatMessageEvent e ) => received++;

		var handler = typeof( Chat ).GetMethod( "OnClientReceive", BindingFlags.NonPublic | BindingFlags.Static );
		var onMessage = typeof( Chat ).GetEvent( "OnMessage", BindingFlags.NonPublic | BindingFlags.Static );
		var callback = (Action<ChatMessageEvent>)Count;
		onMessage.GetAddMethod( true ).Invoke( null, [callback] );
		try
		{
			handler.Invoke( null, [new ChatBroadcastMsg { Message = "forged", SenderId = Guid.Empty }, source, Guid.Empty] );
		}
		finally
		{
			onMessage.GetRemoveMethod( true ).Invoke( null, [callback] );
		}

		return received;
	}

	[TestMethod]
	public void BroadcastFromAPeerIsIgnored()
	{
		Assert.AreEqual( 0, Deliver( new MockConnection( Guid.NewGuid() ) ) );
	}

	[TestMethod]
	public void BroadcastFromTheHostIsShown()
	{
		Assert.AreEqual( 1, Deliver( new HostConnection( Guid.NewGuid() ) ) );
	}
}
