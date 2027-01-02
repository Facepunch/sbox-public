using Sandbox.Physics;
using System;
using System.Collections;
using System.Collections.Generic;

namespace PhysicsTests;

/// <summary>
/// Unit tests for <see cref="PhysicsTraceBuilder"/> tag filtering and collision-rule helpers.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PhysicsTraceBuilderTagsTests
{
	sealed class StubPhysicsWorld : PhysicsWorldInternal
	{
		public StubPhysicsWorld( CollisionRules rules = null )
		{
			CollisionRules = rules ?? new CollisionRules();
		}

		public override bool IsValid => true;
		internal override PhysicsBodyInternal CreateBodyInternal() => throw new NotImplementedException();
		internal override PhysicsBodyInternal CreateBodyInternal( in PhysicsBodySettings settings ) => throw new NotImplementedException();
		internal override Sandbox.Physics.FixedJoint CreateWeldJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 ) => throw new NotImplementedException();
		internal override Sandbox.Physics.SpringJoint CreateSpringJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 ) => throw new NotImplementedException();
		internal override Sandbox.Physics.HingeJoint CreateRevoluteJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 ) => throw new NotImplementedException();
		internal override Sandbox.Physics.SliderJoint CreatePrismaticJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 ) => throw new NotImplementedException();
		internal override Sandbox.Physics.BallSocketJoint CreateSphericalJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 ) => throw new NotImplementedException();
		internal override Sandbox.Physics.ControlJoint CreateMotorJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 ) => throw new NotImplementedException();
		internal override Sandbox.Physics.WheelJoint CreateWheelJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 ) => throw new NotImplementedException();
		internal override Sandbox.Physics.UprightJoint CreateParallelJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 ) => throw new NotImplementedException();
		internal override PhysicsJoint CreateFilterJoint( PhysicsBody body1, PhysicsBody body2 ) => throw new NotImplementedException();
	}

	/// <summary>
	/// Deterministic ordered <see cref="IReadOnlySet{T}"/> so duplicate-handling tests control iteration order.
	/// </summary>
	sealed class OrderedTokenSet( params uint[] items ) : IReadOnlySet<uint>
	{
		readonly uint[] _items = items;
		readonly HashSet<uint> _set = [.. items];

		public int Count => _set.Count;
		public bool Contains( uint item ) => _set.Contains( item );
		public bool IsProperSubsetOf( IEnumerable<uint> other ) => _set.IsProperSubsetOf( other );
		public bool IsProperSupersetOf( IEnumerable<uint> other ) => _set.IsProperSupersetOf( other );
		public bool IsSubsetOf( IEnumerable<uint> other ) => _set.IsSubsetOf( other );
		public bool IsSupersetOf( IEnumerable<uint> other ) => _set.IsSupersetOf( other );
		public bool Overlaps( IEnumerable<uint> other ) => _set.Overlaps( other );
		public bool SetEquals( IEnumerable<uint> other ) => _set.SetEquals( other );
		public IEnumerator<uint> GetEnumerator() => ((IEnumerable<uint>)_items).GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
	}

	static unsafe uint[] ReadTagAny( PhysicsTraceBuilder trace )
	{
		var values = new uint[PhysicsTrace.Request.NumTagFields];
		for ( int i = 0; i < values.Length; i++ ) values[i] = trace.request.TagAny[i];
		return values;
	}

	static unsafe uint[] ReadTagRequire( PhysicsTraceBuilder trace )
	{
		var values = new uint[PhysicsTrace.Request.NumTagFields];
		for ( int i = 0; i < values.Length; i++ ) values[i] = trace.request.TagRequire[i];
		return values;
	}

	static unsafe uint[] ReadTagExclude( PhysicsTraceBuilder trace )
	{
		var values = new uint[PhysicsTrace.Request.NumTagFields];
		for ( int i = 0; i < values.Length; i++ ) values[i] = trace.request.TagExclude[i];
		return values;
	}

	[TestMethod]
	public void WithCollisionRulesSingleTagAsTriggerSetsTriggerFilter()
	{
		var world = new StubPhysicsWorld();
		var triggerBit = world.RuleTagBits.GetMask( new StringToken( "trigger" ).Value );
		Assert.AreNotEqual( 0ul, triggerBit );

		var collideTrace = world.Trace.WithCollisionRules( "solid", asTrigger: false );
		Assert.AreEqual( (byte)0, collideTrace.request.TriggerFilter );
		Assert.AreEqual( 0ul, collideTrace.request.RuleAnyMask & triggerBit );
		Assert.AreNotEqual( 0ul, collideTrace.request.RuleExcludeMask & triggerBit );

		var triggerTrace = world.Trace.WithCollisionRules( "solid", asTrigger: true );
		Assert.AreEqual( (byte)1, triggerTrace.request.TriggerFilter );
		Assert.AreNotEqual( 0ul, triggerTrace.request.RuleAnyMask & triggerBit );
		Assert.AreEqual( 0ul, triggerTrace.request.RuleExcludeMask & triggerBit );
	}

	[TestMethod]
	public void WithCollisionRulesMultipleTagsAsTriggerSetsTriggerFilter()
	{
		var world = new StubPhysicsWorld();
		var triggerBit = world.RuleTagBits.GetMask( new StringToken( "trigger" ).Value );
		Assert.AreNotEqual( 0ul, triggerBit );

		var collideTrace = world.Trace.WithCollisionRules( ["solid", "world"], asTrigger: false );
		Assert.AreEqual( (byte)0, collideTrace.request.TriggerFilter );
		Assert.AreEqual( 0ul, collideTrace.request.RuleAnyMask & triggerBit );

		var triggerTrace = world.Trace.WithCollisionRules( ["solid", "world"], asTrigger: true );
		Assert.AreEqual( (byte)1, triggerTrace.request.TriggerFilter );
		Assert.AreNotEqual( 0ul, triggerTrace.request.RuleAnyMask & triggerBit );
		Assert.AreEqual( 0ul, triggerTrace.request.RuleExcludeMask & triggerBit );
	}

	[TestMethod]
	public void WithAnyTagsTokenSetAppendsDistinctWithoutFloodingSlots()
	{
		var alpha = new StringToken( "trace_alpha" ).Value;
		var beta = new StringToken( "trace_beta" ).Value;
		var gamma = new StringToken( "trace_gamma" ).Value;

		var trace = new PhysicsTraceBuilder()
			.WithAnyTags( "trace_alpha" )
			.WithAnyTags( new OrderedTokenSet( beta, gamma ) );

		var slots = ReadTagAny( trace );
		Assert.AreEqual( alpha, slots[0] );
		Assert.AreEqual( beta, slots[1] );
		Assert.AreEqual( gamma, slots[2] );
		for ( int i = 3; i < slots.Length; i++ )
		{
			Assert.AreEqual( 0u, slots[i], $"Slot {i} should remain empty" );
		}
	}

	[TestMethod]
	public void WithAnyTagsTokenSetDuplicatePreservesEarlierAddedTags()
	{
		var alpha = new StringToken( "trace_dup_alpha" ).Value;
		var beta = new StringToken( "trace_dup_beta" ).Value;
		var gamma = new StringToken( "trace_dup_gamma" ).Value;

		// Encountering duplicate 'alpha' after adding 'beta' must not discard 'beta' or skip 'gamma'.
		var trace = new PhysicsTraceBuilder()
			.WithAnyTags( "trace_dup_alpha" )
			.WithAnyTags( new OrderedTokenSet( beta, alpha, gamma ) );

		var slots = ReadTagAny( trace );
		Assert.AreEqual( alpha, slots[0] );
		Assert.AreEqual( beta, slots[1] );
		Assert.AreEqual( gamma, slots[2] );
		for ( int i = 3; i < slots.Length; i++ )
		{
			Assert.AreEqual( 0u, slots[i], $"Slot {i} should remain empty" );
		}

		// Empty start path and null input should also behave consistently.
		var fromEmpty = new PhysicsTraceBuilder().WithAnyTags( new HashSet<uint> { alpha, beta } );
		var emptySlots = ReadTagAny( fromEmpty );
		CollectionAssert.AreEquivalent( new[] { alpha, beta }, emptySlots.Take( 2 ).ToArray() );
		Assert.AreEqual( 0u, emptySlots[2] );

		var fromNull = fromEmpty.WithAnyTags( (IReadOnlySet<uint>)null );
		CollectionAssert.AreEqual( emptySlots, ReadTagAny( fromNull ) );
	}

	[TestMethod]
	public void TagListOverflowWarnsOncePerFilterListAndPreservesFirstEightTags()
	{
		PhysicsTraceBuilder.ResetOverflowWarnings();
		var warnings = new List<string>();
		void OnEmitted( LogEvent e )
		{
			if ( e.Level == LogLevel.Warn && e.Message.StartsWith( "PhysicsTraceBuilder:", StringComparison.Ordinal ) )
				warnings.Add( e.Message );
		}

		Sandbox.Diagnostics.Logging.OnEmitted += OnEmitted;
		try
		{
			var requireTrace = new PhysicsTraceBuilder();
			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields; i++ )
				requireTrace = requireTrace.WithTag( $"req_{i}" );

			// Duplicates and empty tokens must not trigger an overflow warning.
			requireTrace = requireTrace.WithTag( "req_0" );
			requireTrace = requireTrace.WithTag( "" );
			Assert.AreEqual( 0, warnings.Count );

			// 9th and 10th distinct tags warn once and keep the first 8 slots intact.
			requireTrace = requireTrace.WithTag( "req_8" );
			requireTrace = requireTrace.WithTag( "req_9" );
			Assert.AreEqual( 1, warnings.Count );
			StringAssert.Contains( warnings[0], nameof( PhysicsTrace.Request.TagRequire ) );
			StringAssert.Contains( warnings[0], "req_8" );

			var reqSlots = ReadTagRequire( requireTrace );
			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields; i++ )
				Assert.AreEqual( new StringToken( $"req_{i}" ).Value, reqSlots[i] );

			// TagAny (including IReadOnlySet<uint> overload) warns once independently.
			var anyTokens = Enumerable.Range( 0, PhysicsTrace.Request.NumTagFields + 2 )
				.Select( i => new StringToken( $"any_{i}" ).Value )
				.ToArray();
			var anyTrace = new PhysicsTraceBuilder().WithAnyTags( new OrderedTokenSet( anyTokens ) );
			Assert.AreEqual( 2, warnings.Count );
			StringAssert.Contains( warnings[1], nameof( PhysicsTrace.Request.TagAny ) );
			StringAssert.Contains( warnings[1], "any_8" );

			var anySlots = ReadTagAny( anyTrace );
			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields; i++ )
				Assert.AreEqual( anyTokens[i], anySlots[i] );

			// TagExclude warns once independently.
			var excludeTrace = new PhysicsTraceBuilder();
			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields; i++ )
				excludeTrace = excludeTrace.WithoutTag( $"exc_{i}" );
			excludeTrace = excludeTrace.WithoutTag( "exc_0" );
			Assert.AreEqual( 2, warnings.Count );

			excludeTrace = excludeTrace.WithoutTag( "exc_8" );
			excludeTrace = excludeTrace.WithoutTag( "exc_9" );
			Assert.AreEqual( 3, warnings.Count );
			StringAssert.Contains( warnings[2], nameof( PhysicsTrace.Request.TagExclude ) );
			StringAssert.Contains( warnings[2], "exc_8" );

			var excSlots = ReadTagExclude( excludeTrace );
			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields; i++ )
				Assert.AreEqual( new StringToken( $"exc_{i}" ).Value, excSlots[i] );
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnEmitted -= OnEmitted;
			PhysicsTraceBuilder.ResetOverflowWarnings();
		}
	}
}
