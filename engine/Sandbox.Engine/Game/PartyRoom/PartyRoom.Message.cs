using Sandbox.Engine;

namespace Sandbox;

partial class PartyRoom
{
	const int ProtocolIdentity = 5084;

	enum MessageIdentity : long
	{
		ChatMessage = 1001,
		VoiceMessage = 1002,
		Kicked = 1003,
		JoinRequest = 1004,
	}

	public void SendChatMessage( string text )
	{
		using var bs = ByteStream.Create( 128 );
		bs.Write( ProtocolIdentity );
		bs.Write( MessageIdentity.ChatMessage );
		bs.Write( text );

		steamLobby.SendChatData( bs.ToArray() );
	}

	/// <summary>
	/// Kick a member from the party. Only the owner can kick members.
	/// </summary>
	public void Kick( SteamId friend )
	{
		if ( !Owner.IsMe )
			return;

		using var bs = ByteStream.Create( 128 );
		bs.Write( ProtocolIdentity );
		bs.Write( MessageIdentity.Kicked );
		bs.Write( friend );

		steamLobby.SendChatData( bs.ToArray() );
	}

	void ILobby.OnMemberMessage( Friend friend, ByteStream stream )
	{
		var protocol = stream.Read<int>();

		if ( protocol != ProtocolIdentity )
		{
			Log.Warning( $"Unknown Protocol from {friend}" );
			return;
		}

		var ident = stream.Read<MessageIdentity>();

		if ( ident == MessageIdentity.ChatMessage )
		{
			if ( Platform.Chat.IsMuted( friend.Id ) )
				return;

			var contents = stream.Read<string>();
			contents = Utility.Steam.FilterChat( contents, friend.Id );

			Log.Info( $"[Party] {friend}: {contents}" );

			OnChatMessage?.Invoke( friend, contents );

			using ( GlobalContext.MenuScope() )
			{
				Event.EventSystem.RunInterface<IEventListener>( x => x.OnChatMessage( friend, contents ) );
			}

			return;
		}
		else if ( ident == MessageIdentity.Kicked )
		{
			var kicked = new Friend( stream.Read<ulong>() );
			if ( !kicked.IsMe )
				return;

			if ( friend.Id != Owner.Id )
				return;

			// kicked, leave the party
			Leave();
			return;
		}

		Log.Warning( $"Unhandled message from {friend}" );

	}
}
