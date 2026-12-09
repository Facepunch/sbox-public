using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Sandbox.Internal;

namespace SystemTests;

// The safe readers and codecs lock by enumerating members. A runtime update that adds a virtual has to land here.
[TestClass]
public class SafeCodecCoverageTest
{
	static string Signature( MethodInfo method ) => $"{method.Name}({string.Join( ",", method.GetParameters().Select( p => p.ParameterType ) )})";

	// Every public or protected virtual the raw type has, other than object's
	static IEnumerable<MethodInfo> Virtuals( Type type ) => type
		.GetMethods( BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic )
		.Where( m => m.IsVirtual && !m.IsFinal && (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly) )
		.Where( m => m.GetBaseDefinition().DeclaringType != typeof( object ) && m.DeclaringType != typeof( MarshalByRefObject ) );

	static void AssertCovered( Type raw, Type safe, params string[] notCodec )
	{
		var overridden = safe.GetMethods( BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly )
			.Select( Signature ).ToHashSet();
		var virtuals = Virtuals( raw ).Select( Signature ).ToHashSet();

		var uncovered = virtuals.Where( x => !overridden.Contains( x ) && !notCodec.Contains( x ) ).Order().ToArray();
		Assert.AreEqual( 0, uncovered.Length, $"{safe.Name} must lock or list as not reaching the codec: {string.Join( ", ", uncovered )}" );

		var stale = notCodec.Where( x => !virtuals.Contains( x ) ).ToArray();
		Assert.AreEqual( 0, stale.Length, $"{safe.Name} lists members {raw.Name} no longer has: {string.Join( ", ", stale )}" );
	}

	[TestMethod]
	public void StreamReaderLocksEveryCodecEntry() => AssertCovered( typeof( StreamReader ), typeof( SafeStreamReader ),
		"Close()", "Dispose(System.Boolean)", "get_BaseStream()", "get_CurrentEncoding()" );

	[TestMethod]
	public void BinaryReaderLocksEveryCodecEntry() => AssertCovered( typeof( BinaryReader ), typeof( SafeBinaryReader ),
		"get_BaseStream()", "Close()", "Dispose(System.Boolean)", "FillBuffer(System.Int32)", "Read(System.Byte[],System.Int32,System.Int32)", "Read(System.Span`1[System.Byte])",
		"ReadBoolean()", "ReadByte()", "ReadBytes(System.Int32)",
		"ReadDecimal()", "ReadDouble()", "ReadExactly(System.Span`1[System.Byte])", "ReadHalf()", "ReadInt16()", "ReadInt32()", "ReadInt64()", "ReadSByte()", "ReadSingle()",
		"ReadUInt16()", "ReadUInt32()", "ReadUInt64()" );

	[TestMethod]
	public void DecoderLocksEveryCodecEntry() => AssertCovered( typeof( Decoder ), typeof( SafeDecoder ) );

	[TestMethod]
	public void EncoderLocksEveryCodecEntry() => AssertCovered( typeof( Encoder ), typeof( SafeEncoder ) );

	// The framework calls these with its own arrays and streams, so the bridge seals every one and a package override gets a game pool copy
	[TestMethod]
	public void StreamBridgeSealsEveryBufferEntry()
	{
		Type[] passed = [typeof( byte[] ), typeof( Span<byte> ), typeof( ReadOnlySpan<byte> ), typeof( Memory<byte> ), typeof( ReadOnlyMemory<byte> ), typeof( Stream ), typeof( IAsyncResult )];

		var open = Virtuals( typeof( Stream ) )
			.Where( m => m.GetParameters().Any( p => passed.Contains( p.ParameterType ) ) )
			.Select( m => typeof( SafeStreamBridge ).GetMethod( m.Name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, m.GetParameters().Select( p => p.ParameterType ).ToArray() ) )
			.Where( m => !m.IsFinal ).Select( Signature ).Order().ToArray();

		Assert.AreEqual( 0, open.Length, $"SafeStreamBridge must seal: {string.Join( ", ", open )}" );
	}

	// Non-virtual and sealed members can't be locked by an override, each one here is denied or redirected
	[TestMethod]
	public void StreamReaderNonVirtualsAreKnown()
	{
		var members = typeof( StreamReader ).GetMethods( BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly )
			.Where( m => !m.IsVirtual || m.IsFinal ).Select( Signature ).Order().ToArray();

		CollectionAssert.AreEquivalent( new[] { "DiscardBufferedData()", "get_EndOfStream()" }, members );
	}

	// None of these decode
	[TestMethod]
	public void BinaryReaderNonVirtualsAreKnown()
	{
		var members = typeof( BinaryReader ).GetMethods( BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly )
			.Where( m => !m.IsVirtual || m.IsFinal ).Select( Signature ).Order().ToArray();

		CollectionAssert.AreEquivalent( new[] { "Dispose()", "Read7BitEncodedInt()", "Read7BitEncodedInt64()" }, members );
	}
}
