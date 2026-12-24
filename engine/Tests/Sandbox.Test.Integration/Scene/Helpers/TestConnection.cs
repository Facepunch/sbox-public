using System;
using System.Collections.Generic;
using Sandbox.Internal;
using Sandbox.Network;

namespace SceneTests;

#nullable enable

internal sealed class TestConnection : Connection
{
	public record struct Message( byte[] Raw, InternalMessageType Type, object? Payload = null );

	public List<Message> Messages { get; } = new();

	/// <summary>
	/// Every packet as it went on the wire, before decoding.
	/// </summary>
	public List<byte[]> Wire { get; } = new();

	public override bool IsHost { get; }

	public TestConnection( Guid id, bool isHost = false )
	{
		IsHost = isHost;
		Id = id;
	}

	public TestConnection()
	{

	}

	public void ProcessMessages( InternalMessageType type, Action<ByteStream> callback )
	{
		foreach ( var m in Messages.Where( p => p.Type == type ) )
		{
			using var reader = ByteStream.CreateReader( m.Payload as byte[] );
			callback( reader );
		}
	}

	internal override void InternalSend( NetPacket packet, NetFlags flags )
	{
		var data = packet.Span;
		if ( data[0] == FlagChunk )
			throw new NotImplementedException( "TestConnection does not support chunked messages" );

		Wire.Add( data.ToArray() );

		// Decode the wire envelope with the scene baseline this peer would have, and dispatch by InternalMessageType.
		var decoded = Connection.Decode( data, JoinBaseline );
		var reader = ByteStream.CreateReader( decoded );

		var type = reader.Read<InternalMessageType>();

		switch ( type )
		{
			case InternalMessageType.Packed:
				Messages.Add( new Message( decoded.ToArray(), type, GlobalGameNamespace.TypeLibrary.FromBytes<object>( ref reader ) ) );
				break;

			default:
				Messages.Add( new Message( decoded.ToArray(), type, reader.GetRemainingBytes().ToArray() ) );
				break;
		}

		reader.Dispose();
	}

	internal override void InternalRecv( NetworkSystem.MessageHandler handler )
	{

	}

	internal override void InternalClose( int closeCode, string closeReason )
	{

	}
}
