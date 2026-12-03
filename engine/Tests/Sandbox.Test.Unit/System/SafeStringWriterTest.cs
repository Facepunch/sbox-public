using System;
using System.Globalization;
using System.IO;
using System.Threading;
using Sandbox.Internal;

namespace SystemTests;

[TestClass]
public class SafeStringWriterTest
{
	[TestMethod]
	public void WritesLikeStringWriter()
	{
		using var expected = new StringWriter( CultureInfo.InvariantCulture );
		using var actual = new SafeStringWriter( CultureInfo.InvariantCulture );

		foreach ( TextWriter writer in new TextWriter[] { expected, actual } )
		{
			writer.Write( 'a' );
			writer.Write( "bc" );
			writer.Write( (string)null );
			writer.Write( new[] { 'd', 'e', 'f' }, 1, 2 );
			writer.Write( "gh".AsSpan() );
			writer.Write( 1.5f );
			writer.Write( "{0}-{1}", 1, 2 );
			writer.WriteLine();
			writer.WriteLine( "line" );
			writer.WriteLine( "span".AsSpan() );
			writer.WriteAsync( "async" ).Wait();
			writer.WriteLineAsync( 'x' ).Wait();
			writer.Flush();
		}

		Assert.AreEqual( expected.ToString(), actual.ToString() );
		Assert.AreEqual( expected.Encoding, actual.Encoding );
		Assert.AreSame( CultureInfo.InvariantCulture, actual.FormatProvider );
	}

	[TestMethod]
	public void SharesItsBuilder()
	{
		var sb = new SafeStringBuilder( "seed" );
		using var writer = new SafeStringWriter( sb );
		writer.Write( "!" );

		Assert.AreSame( sb, writer.GetStringBuilder() );
		Assert.AreEqual( "seed!", sb.ToString() );

		sb.Length = 1;
		Assert.AreEqual( "s", writer.ToString() );
	}

	[TestMethod]
	public void ConcurrentWritesStayIntact()
	{
		const int threads = 4;
		const int writes = 5_000;
		const string chunk = "0123456789abcdef";

		using var writer = new SafeStringWriter();
		using var barrier = new Barrier( threads );
		Exception failure = null;

		var workers = Enumerable.Range( 0, threads ).Select( _ => new Thread( () =>
		{
			barrier.SignalAndWait();
			try
			{
				for ( int i = 0; i < writes; i++ )
					writer.Write( chunk );
			}
			catch ( Exception e ) { failure = e; }
		} )
		{ IsBackground = true } ).ToArray();

		foreach ( var worker in workers ) worker.Start();
		foreach ( var worker in workers ) worker.Join();

		Assert.IsNull( failure, $"Writer threw: {failure}" );

		var text = writer.ToString();
		Assert.AreEqual( threads * writes * chunk.Length, text.Length );
		for ( int i = 0; i < text.Length; i += chunk.Length )
			Assert.AreEqual( chunk, text.Substring( i, chunk.Length ), $"Corrupt write at {i}" );
	}
}
