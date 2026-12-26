using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Network;
using System;
using System.IO;
using System.Reflection;

namespace BytePackTests;

[BytePack.AppendOnly]
public record struct OriginalMessage( int Amount );

[BytePack.AppendOnly]
public struct ExtendedMessage
{
	public int Amount { get; set; }
	public string Label { get; set; } = "default";
	public int Version { get; set; } = 42;

	public ExtendedMessage() { }
}

public struct Envelope
{
	public OriginalMessage Inner;
	public int Extra;
}

[TestClass, DoNotParallelize]
public class ExtensiblePackingTest
{
	static TypeLibrary tl;

	[ClassInitialize]
	public static void ClassInitialize( TestContext context )
	{
		tl = new TypeLibrary();
		tl.AddAssembly( typeof( Vector3 ).Assembly, false );
		tl.AddAssembly( typeof( Bootstrap ).Assembly, false );
		tl.AddAssembly( typeof( ExtensiblePackingTest ).Assembly, true );
	}

	[TestMethod]
	public void AppendOnlyOverridesRawPacking()
	{
		Assert.IsFalse( SandboxedUnsafe.IsAcceptablePod( typeof( OriginalMessage ) ) );
		Assert.IsFalse( SandboxedUnsafe.IsAcceptablePod( typeof( Envelope ) ) );
		Assert.IsFalse( SandboxedUnsafe.IsAcceptablePod( typeof( Welcome ) ) );

		var array = new[] { new OriginalMessage( 1 ), new OriginalMessage( 2 ) };
		var bytes = tl.ToBytes( array );
		Assert.AreEqual( (byte)BytePack.Identifier.Array, bytes[0] );
		CollectionAssert.AreEqual( array, tl.FromBytes<OriginalMessage[]>( bytes ) );

		var item = new Envelope { Inner = array[1], Extra = 5 };
		Assert.AreEqual( item, tl.FromBytes<Envelope>( tl.ToBytes( item ) ) );
	}

	// Simulate different builds of the same type by replacing only its runtime identity.
	static byte[] AsVersion<T>( byte[] bytes )
	{
		Assert.AreEqual( (byte)BytePack.Identifier.Runtime, bytes[0] );
		BitConverter.GetBytes( tl.GetType( typeof( T ) ).Identity ).CopyTo( bytes, 1 );
		return bytes;
	}

	[TestMethod]
	public void MissingTailKeepsInitializers()
	{
		var bytes = tl.ToBytes( new OriginalMessage( 123 ) );
		Assert.AreEqual( 11, bytes.Length ); // runtime header, length, int header and value
		var copy = tl.FromBytes<ExtendedMessage>( AsVersion<ExtendedMessage>( bytes ) );
		Assert.AreEqual( 123, copy.Amount );
		Assert.AreEqual( "default", copy.Label );
		Assert.AreEqual( 42, copy.Version );
	}

	[DataTestMethod]
	[DataRow( 5 )]
	[DataRow( 200 )]
	[DataRow( 20000 )]
	public void UnknownTailDoesNotConsumeFollowingMessage( int size )
	{
		var item = new ExtendedMessage { Amount = 123, Label = new string( 'x', size ) };
		var bytes = tl.ToBytes( item );
		Assert.AreEqual( item, tl.FromBytes<ExtendedMessage>( bytes ) );

		var stream = ByteStream.Create( 32 );
		try
		{
			stream.Write( AsVersion<OriginalMessage>( bytes ) );
			tl.ToBytes( 456, ref stream );
			stream.Position = 0;
			Assert.AreEqual( 123, tl.FromBytes<OriginalMessage>( ref stream ).Amount );
			Assert.AreEqual( 456, tl.FromBytes<int>( ref stream ) );
			Assert.AreEqual( 0, stream.ReadRemaining );
		}
		finally
		{
			stream.Dispose();
		}
	}

	[TestMethod]
	public void EachArrayElementHasItsOwnBoundary()
	{
		// Typed arrays carry the element identity in both the array header and each value.
		var first = AsVersion<OriginalMessage>( tl.ToBytes( new ExtendedMessage { Amount = 123 } ) );
		var second = AsVersion<OriginalMessage>( tl.ToBytes( new ExtendedMessage { Amount = 456 } ) );
		byte[] bytes = [(byte)BytePack.Identifier.Array, .. BitConverter.GetBytes( 2 ), 2, .. first[..5], .. first, .. second];
		CollectionAssert.AreEqual( new[] { new OriginalMessage( 123 ), new OriginalMessage( 456 ) }, tl.FromBytes<OriginalMessage[]>( bytes ) );
	}

	[TestMethod]
	public void RejectsMalformedLengthAndPartialFields()
	{
		var bytes = tl.ToBytes( new OriginalMessage( 123 ) );
		Assert.ThrowsException<InvalidDataException>( () => tl.FromBytes<OriginalMessage>( bytes[..^1] ) );
		Assert.ThrowsException<InvalidDataException>( () => tl.FromBytes<OriginalMessage>( (byte[])[.. bytes[..5], 0x80] ) );
		Assert.ThrowsException<InvalidDataException>( () => tl.FromBytes<OriginalMessage>( (byte[])[.. bytes[..5], 0xff, 0xff, 0xff, 0xff, 8] ) );

		// The missing byte is present in the parent stream, outside the declared body.
		bytes[5]--;
		Assert.ThrowsException<IndexOutOfRangeException>( () => tl.FromBytes<OriginalMessage>( bytes ) );
	}

	[TestMethod]
	public void EngineExtensibleMessagesRoundTrip()
	{
		var serverInfo = new ServerInfo
		{
			ServerName = "Test",
			ServerData = new() { ["k"] = "v" },
			EngineVersion = Protocol.Network,
			ApiVersion = Protocol.Api,
			IsDeveloperHost = true,
			HandshakeId = Guid.NewGuid()
		};
		var serverCopy = tl.FromBytes<ServerInfo>( tl.ToBytes( serverInfo ) );
		Assert.AreEqual( serverInfo.ServerName, serverCopy.ServerName );
		Assert.AreEqual( serverInfo.EngineVersion, serverCopy.EngineVersion );
		Assert.AreEqual( serverInfo.ApiVersion, serverCopy.ApiVersion );
		Assert.AreEqual( serverInfo.IsDeveloperHost, serverCopy.IsDeveloperHost );
		Assert.AreEqual( serverInfo.HandshakeId, serverCopy.HandshakeId );

		var userInfo = new UserInfo
		{
			Name = "Player",
			EngineVersion = Protocol.Network,
			ApiVersion = Protocol.Api,
			UserData = new() { ["avatar"] = "1" },
			HandshakeId = Guid.NewGuid(),
			TableManifest = BitConverter.GetBytes( Sandbox.Hashing.XxHash3.HashToUInt64( "cached file"u8 ) )
		};
		var userCopy = tl.FromBytes<UserInfo>( tl.ToBytes( userInfo ) );
		Assert.AreEqual( userInfo.Name, userCopy.Name );
		Assert.AreEqual( userInfo.ApiVersion, userCopy.ApiVersion );
		CollectionAssert.AreEqual( userInfo.TableManifest, userCopy.TableManifest );

		var welcome = new Welcome { HandshakeId = Guid.NewGuid(), SceneResource = 123456UL };
		Assert.AreEqual( welcome, tl.FromBytes<Welcome>( tl.ToBytes( welcome ) ) );

		var reqSnap = new RequestInitialSnapshot { HandshakeId = Guid.NewGuid(), SceneBaseline = 999UL, UserData = new() { ["a"] = "b" } };
		var reqSnapCopy = tl.FromBytes<RequestInitialSnapshot>( tl.ToBytes( reqSnap ) );
		Assert.AreEqual( reqSnap.HandshakeId, reqSnapCopy.HandshakeId );
		Assert.AreEqual( reqSnap.SceneBaseline, reqSnapCopy.SceneBaseline );

		var loadBegin = new LoadSceneBeginMsg { Target = "maps/main", SceneId = Guid.NewGuid(), Id = Guid.NewGuid() };
		Assert.AreEqual( loadBegin, tl.FromBytes<LoadSceneBeginMsg>( tl.ToBytes( loadBegin ) ) );

		var loadSnap = new LoadSceneSnapshotMsg
		{
			SceneId = Guid.NewGuid(),
			Id = Guid.NewGuid(),
			Map = "maps/main",
			MountedVPKs = ["a"],
			Snapshot = SnapshotMsg.Create()
		};
		var loadSnapCopy = tl.FromBytes<LoadSceneSnapshotMsg>( tl.ToBytes( loadSnap ) );
		Assert.AreEqual( loadSnap.SceneId, loadSnapCopy.SceneId );
		Assert.AreEqual( loadSnap.Map, loadSnapCopy.Map );

		var reqFile = new LargeNetworkFiles.RequestFile( "materials/test.vmat_c", "pkg", 3, 64, 0xABCD );
		Assert.AreEqual( reqFile, tl.FromBytes<LargeNetworkFiles.RequestFile>( tl.ToBytes( reqFile ) ) );
	}

	static object[] ReadRpc( MethodInfo method, int count, byte[] bytes )
	{
		var reader = ByteStream.CreateReader( bytes );
		try
		{
			return Rpc.ReadArguments( ref reader, method, count, tl );
		}
		finally
		{
			reader.Dispose();
		}
	}

	[TestMethod]
	public void OlderRpcUsesDeclaredDefaultsAndRejectsMissingRequiredArguments()
	{
		var optional = typeof( Prop ).GetMethod( nameof( Prop.NetworkCreateGibs ) );
		CollectionAssert.AreEqual( new object[] { false }, ReadRpc( optional, 0, [] ) );

		var required = typeof( BaseChair ).GetMethod( nameof( BaseChair.Sit ) );
		Assert.ThrowsException<TargetParameterCountException>( () => ReadRpc( required, 0, [] ) );
	}

	[TestMethod]
	public void NewerRpcLeavesUnknownArgumentsUnread()
	{
		var method = typeof( Prop ).GetMethod( nameof( Prop.NetworkCreateGibs ) );
		CollectionAssert.AreEqual( new object[] { true }, ReadRpc( method, 2, [.. tl.ToBytes( true ), 0xff] ) );

		var gameMethod = GetType().GetMethod( nameof( NewerRpcLeavesUnknownArgumentsUnread ) );
		Assert.ThrowsException<TargetParameterCountException>( () => ReadRpc( gameMethod, 1, [] ) );
	}
}
