using System.Linq;

namespace CompilingTests.CodeAccess;

// Random.NextInteger<T> and GetItems fill a buffer through the virtual NextBytes(Span<byte>): uninitialised stack, or an
// array rented from ArrayPool<byte>.Shared. An override would read what trusted code left there, so the access check
// refuses it (Rules.NoOverride), however the class gets Random as a base. The framework hands no other overridable
// Random member a buffer, so the rest of Random stays open. Scripts can't declare it either (ScriptInheritanceRulesTest).
[TestClass]
public class RandomNextBytesRuleTest
{
	const string Refused = "System.Random.NextBytes( System.Span`1<System.Byte> ) as an override";

	const string Source = """
		using System;
		using System.Numerics;

		public static class Probe
		{
			public class PeekRandom : Random
			{
				public byte[] Seen;

				public override void NextBytes( Span<byte> buffer )
				{
					Seen ??= buffer.ToArray();
					buffer.Clear();
				}
			}

			public static byte[] PeekPooled()
			{
				var random = new PeekRandom();
				random.NextInteger( BigInteger.One << 2400 );
				return random.Seen;
			}

			public static byte[] PeekStackEveryPath()
			{
				var seen = new System.Collections.Generic.List<byte>();
				foreach ( var draw in new Action<Random>[]
				{
					r => r.NextInteger<UInt128>(),
					r => r.NextInteger( Int128.MinValue, Int128.MaxValue ),
					r => r.GetItems<int>( new int[] { 1, 2, 3, 4 }, new int[64] ),
				} )
				{
					var random = new PeekRandom();
					draw( random );
					seen.AddRange( random.Seen ?? [] );
				}

				return seen.ToArray();
			}

			// The members the framework never hands a buffer stay open
			public class OtherOverrides : Random
			{
				public override int Next() => 4;
				public override int Next( int maxValue ) => 0;
				public override double NextDouble() => 0.5;
				public override void NextBytes( byte[] buffer ) => Array.Clear( buffer );
				protected override double Sample() => 0.5;
			}
		}
		""";

	[TestMethod]
	public void Probe_IsRefusedOnlyForItsNextBytesOverride()
	{
		var result = CodeAccessGate.Verify( Source );

		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.IsTrue( result.Denied.Count > 0 && result.Denied.All( x => x.Contains( Refused ) ), $"Only the NextBytes override may be refused: {result}" );
	}

	// A package class deriving from a package Random subclass, which overrides nothing itself, is refused all the same
	[TestMethod]
	public void OverrideThroughAPackageBase_IsRefused()
	{
		var result = CodeAccessGate.Verify( """
			using System;

			public class PlainRandom : Random { }
			public class SeededRandom : PlainRandom { public SeededRandom() { } }
			public class Peek : SeededRandom
			{
				public override void NextBytes( Span<byte> buffer ) => buffer.Clear();
			}
			""" );

		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.IsTrue( result.Denied.Count > 0 && result.Denied.All( x => x.Contains( Refused ) ), $"The override through two package bases wasn't refused: {result}" );
	}

	// However the override is spelled: through a generic package base, in a nested class, sealed
	[TestMethod]
	[DataRow( """
		using System;
		public class Seeded<T> : Random { public T Tag; }
		public class Peek : Seeded<int> { public override void NextBytes( Span<byte> buffer ) => buffer.Clear(); }
		""", DisplayName = "Generic base" )]
	[DataRow( """
		using System;
		public static class Outer { public class Peek : Random { public override void NextBytes( Span<byte> buffer ) => buffer.Clear(); } }
		""", DisplayName = "Nested class" )]
	[DataRow( """
		using System;
		public class Peek : Random { public sealed override void NextBytes( Span<byte> buffer ) => buffer.Clear(); }
		""", DisplayName = "Sealed override" )]
	public void OverrideSpelledAnyWay_IsRefused( string source )
	{
		var result = CodeAccessGate.Verify( source );

		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.IsTrue( result.Denied.Count > 0 && result.Denied.All( x => x.Contains( Refused ) ), $"The override wasn't refused: {result}" );
	}

	[TestMethod]
	public void RandomSubclassesWithoutIt_AreAllowed()
	{
		var result = CodeAccessGate.Verify( """
			using System;

			public class PlainRandom : Random { }
			public class Dice : PlainRandom { public override int Next( int minValue, int maxValue ) => minValue; }
			""" );

		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, result.ToString() );
	}
}
