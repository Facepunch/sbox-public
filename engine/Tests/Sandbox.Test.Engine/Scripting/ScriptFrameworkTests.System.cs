namespace ScriptingTests;

public partial class ScriptFrameworkTests
{
	/// <summary>
	/// Parses names, rejects unknown values and enumerates the declared constants.
	/// </summary>
	[TestMethod]
	public void ScriptsParseAndEnumerateEnums()
	{
		Check( """
			using System.IO;
			if (!System.Enum.TryParse<SeekOrigin>("end", true, out var end))
			{
			    return false;
			}
			if (System.Enum.TryParse<SeekOrigin>("missing", out var missing))
			{
			    return false;
			}
			return end == System.Enum.Parse<SeekOrigin>("End") && System.Enum.GetNames<SeekOrigin>().Length == System.Enum.GetValues<SeekOrigin>().Length;
			""" );
	}

	/// <summary>
	/// Epoch conversions preserve negative timestamps and millisecond precision.
	/// </summary>
	[TestMethod]
	public void ScriptsRoundTripUnixTimestamps()
	{
		Check( """
			var t = System.DateTimeOffset.FromUnixTimeMilliseconds(-1500L);
			return t.ToUnixTimeMilliseconds() == -1500L && t.ToUnixTimeSeconds() == -2L && System.DateTimeOffset.FromUnixTimeSeconds(2L).ToUnixTimeMilliseconds() == 2000L;
			""" );
	}

	/// <summary>
	/// Numeric conversions parse and format values in each supported base.
	/// </summary>
	[TestMethod]
	public void ScriptsConvertIntegerBases()
	{
		Check( """
			var n = System.Convert.ToInt32("FF", 16);
			return n == 255 && System.Convert.ToString(n, 2) == "11111111" && System.Convert.ToString(n, 8) == "377" && System.Convert.ToString(n, 10) == "255";
			""" );
	}

	/// <summary>
	/// Stopping and restarting a stopwatch updates its running state.
	/// </summary>
	[TestMethod]
	public void ScriptsTimeWork()
	{
		Check( """
			var timer = System.Diagnostics.Stopwatch.StartNew();
			timer.Stop();
			if (timer.IsRunning || timer.ElapsedMilliseconds < 0L)
			{
			    return false;
			}
			timer.Restart();
			return timer.IsRunning && timer.Elapsed.Ticks >= 0L;
			""" );
	}

	/// <summary>
	/// Version components compare numerically and malformed strings fail to parse.
	/// </summary>
	[TestMethod]
	public void ScriptsCompareVersions()
	{
		Check( """
			var current = System.Version.Parse("1.10.4.2");
			if (!System.Version.TryParse("1.9", out var older))
			{
			    return false;
			}
			return current.CompareTo(older) > 0 && current.Major == 1 && current.Minor == 10 && current.Build == 4 && current.Revision == 2 && !System.Version.TryParse("abc", out var bad);
			""" );
	}

	/// <summary>
	/// A failed null guard preserves the supplied argument name in a typed catch.
	/// </summary>
	[TestMethod]
	public void ScriptsReportInvalidArguments()
	{
		Check( """
			try
			{
			    System.ArgumentNullException.ThrowIfNull(null, "player");
			}
			catch (System.ArgumentNullException e)
			{
			    return e.ParamName == "player" && new System.InvalidOperationException("closed").Message == "closed";
			}
			return false;
			""" );
	}

	/// <summary>
	/// An unnamed numeric value fails validation and a combined flags value retains both flags.
	/// </summary>
	[TestMethod]
	public void ScriptsCheckEnumValuesAndFlags()
	{
		Check( """
			using System.Text.RegularExpressions;
			var options = RegexOptions.IgnoreCase | RegexOptions.Multiline;
			return options.HasFlag(RegexOptions.IgnoreCase) && !options.HasFlag(RegexOptions.Singleline) && System.Enum.IsDefined<System.IO.FileMode>(System.IO.FileMode.Open) && !System.Enum.IsDefined<System.IO.FileMode>((System.IO.FileMode)999);
			""" );
	}

	/// <summary>
	/// Invariant parsing respects the supplied UTC offset and rejects an invalid exact-format input.
	/// </summary>
	[TestMethod]
	public void ScriptsParseOffsetTimestamps()
	{
		Check( """
			using System.Globalization;
			var c = CultureInfo.InvariantCulture;
			var value = System.DateTimeOffset.Parse("1970-01-01T01:00:02+01:00", c);
			var parsed = System.DateTimeOffset.TryParseExact("1970-01-01T00:00:02+00:00", "yyyy-MM-dd'T'HH:mm:sszzz", c, DateTimeStyles.None, out var exact);
			return parsed && exact.ToUnixTimeSeconds() == 2L && value.ToUnixTimeSeconds() == 2L && !System.DateTimeOffset.TryParse("invalid", out var missing);
			""" );
	}

	/// <summary>
	/// Static and incremental hashes include each value in order.
	/// </summary>
	[TestMethod]
	public void ScriptsCombineHashCodes()
	{
		Check( """
			var hash = new System.HashCode();
			hash.Add<int>(10);
			hash.Add<int>(20);
			var eight = System.HashCode.Combine<int,int,int,int,int,int,int,int>(1,2,3,4,5,6,7,8);
			var incremental = new System.HashCode();
			for (var i = 1; i <= 8; i++)
			{
			    incremental.Add<int>(i);
			}
			return incremental.ToHashCode() == eight && hash.ToHashCode() == System.HashCode.Combine<int,int>(10,20);
			""" );
	}

	/// <summary>
	/// Cancellation preserves its token and timeouts can be caught independently.
	/// </summary>
	[TestMethod]
	public void ScriptsHandleCancellationSeparatelyFromTimeout()
	{
		Check( """
			using System.Threading;
			using System.Threading.Tasks;
			var token = new CancellationToken(true);
			var cancelled = false;
			try
			{
			    throw new TaskCanceledException("cancelled", null, token);
			}
			catch (System.OperationCanceledException e)
			{
			    cancelled = e.CancellationToken.IsCancellationRequested;
			}
			try
			{
			    throw new System.TimeoutException("late");
			}
			catch (System.TimeoutException e)
			{
			    return cancelled && e.Message == "late";
			}
			return false;
			""" );
	}

	/// <summary>
	/// A callback can complete a task once and hand the result back to its caller.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsCompleteCallbackTasks()
	{
		var script = Game.Scripting.CreateScript( """
			using System.Threading.Tasks;
			var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
			Action<int> done = value => { source.TrySetResult(value); };
			done(42);
			done(7);
			return source.Task;
			""" );
		var task = script.RunAndReturn<System.Threading.Tasks.Task<int>>();
		Assert.IsNull( script.LastError, script.LastError?.Message );
		Assert.AreEqual( 42, await task );
	}

	/// <summary>
	/// Cancellation and failure complete a pending task once and preserve the supplied exception.
	/// </summary>
	[TestMethod]
	public void ScriptsCancelAndFaultCallbackTasks()
	{
		var source = new System.Threading.Tasks.TaskCompletionSource<int>();
		var cancel = Game.Scripting.CreateScript( "return source.TrySetCanceled();" );
		Assert.IsTrue( cancel.With( "source", source ).RunAndReturn<bool>(), cancel.LastError?.Message );
		Assert.IsTrue( source.Task.IsCanceled );
		Assert.IsFalse( cancel.With( "source", source ).RunAndReturn<bool>() );

		source = new System.Threading.Tasks.TaskCompletionSource<int>();
		var fail = Game.Scripting.CreateScript( "return source.TrySetException(error);" );
		var error = new System.TimeoutException();
		Assert.IsTrue( fail.With( "source", source ).With( "error", error ).RunAndReturn<bool>(), fail.LastError?.Message );
		Assert.AreSame( error, source.Task.Exception?.InnerException );
	}

	/// <summary>
	/// A zero timeout distinguishes an available permit from an occupied one without blocking the game thread.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsAcquireSemaphorePermits()
	{
		using var gate = new System.Threading.SemaphoreSlim( 1, 1 );
		var take = Game.Scripting.CreateScript( "return gate.WaitAsync(0, System.Threading.CancellationToken.None);" );
		Assert.IsTrue( await take.With( "gate", gate ).RunAndReturn<System.Threading.Tasks.Task<bool>>() );
		Assert.IsFalse( await take.With( "gate", gate ).RunAndReturn<System.Threading.Tasks.Task<bool>>() );
		var release = Game.Scripting.CreateScript( "gate.Release(); return gate.CurrentCount;" );
		Assert.AreEqual( 1, release.With( "gate", gate ).RunAndReturn<int>(), release.LastError?.Message );
	}

	/// <summary>
	/// Value tasks preserve completed results and follow pending tasks to completion.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsAdaptValueTasks()
	{
		var completed = Game.Scripting.CreateScript( "var value = new System.Threading.Tasks.ValueTask<int>(17); return value.IsCompletedSuccessfully && value.AsTask().IsCompletedSuccessfully;" );
		Assert.IsTrue( completed.RunAndReturn<bool>(), completed.LastError?.Message );

		var source = new System.Threading.Tasks.TaskCompletionSource<int>();
		var adapt = Game.Scripting.CreateScript( "return new System.Threading.Tasks.ValueTask<int>(pending).AsTask();" );
		var pending = adapt.With( "pending", source.Task ).RunAndReturn<System.Threading.Tasks.Task<int>>();
		Assert.IsNotNull( pending, adapt.LastError?.Message );
		Assert.IsFalse( pending.IsCompleted );
		source.SetResult( 23 );
		Assert.AreEqual( 23, await pending );
	}

	/// <summary>
	/// A non-generic value task follows the task supplied by the host.
	/// </summary>
	[TestMethod]
	public async System.Threading.Tasks.Task ScriptsAdaptTasksWithoutResults()
	{
		var source = new System.Threading.Tasks.TaskCompletionSource();
		var script = Game.Scripting.CreateScript( "var value = new System.Threading.Tasks.ValueTask(pending); return value.AsTask();" );
		var pending = script.With( "pending", source.Task ).RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNotNull( pending, script.LastError?.Message );
		Assert.IsFalse( pending.IsCompleted );
		source.SetResult();
		await pending;
	}

	/// <summary>
	/// Duration and timestamp subtraction retain the expected elapsed time.
	/// </summary>
	[TestMethod]
	public void ScriptsCalculateTimestampOffsets()
	{
		Check( """
			var start = System.DateTimeOffset.FromUnixTimeSeconds(123);
			var minute = System.TimeSpan.FromMinutes(1);
			var end = start.AddDays(1).AddHours(2).AddMinutes(3).AddSeconds(4).Add(minute);
			return end.Subtract(minute).Subtract(start).TotalSeconds == 93784;
			""" );
	}

	/// <summary>
	/// Ambient formatting and resource cultures retain their host values.
	/// </summary>
	[TestMethod]
	public void ScriptsObserveCurrentCultures()
	{
		var script = Game.Scripting.CreateScript( "return System.Globalization.CultureInfo.CurrentCulture.Name + \"|\" + System.Globalization.CultureInfo.CurrentUICulture.Name;" );
		var expected = System.Globalization.CultureInfo.CurrentCulture.Name + "|" + System.Globalization.CultureInfo.CurrentUICulture.Name;
		Assert.AreEqual( expected, script.RunAndReturn<string>(), script.LastError?.Message );
	}

	/// <summary>
	/// Counts and wraparound rotations work at both 32-bit and 64-bit widths.
	/// </summary>
	[TestMethod]
	public void ScriptsCountAndRotateIntegerBits()
	{
		Check( """
			return System.Numerics.BitOperations.PopCount(3u) == 2
			    && System.Numerics.BitOperations.LeadingZeroCount(1u) == 31
			    && System.Numerics.BitOperations.TrailingZeroCount(8UL) == 3
			    && System.Numerics.BitOperations.RotateRight(1u, 1) == 2147483648u
			    && System.Numerics.BitOperations.RotateLeft(9223372036854775808UL, 1) == 1UL;
			""" );
	}

	/// <summary>
	/// Numeric and boolean conversions accept plain strings and explicit number formats.
	/// </summary>
	[TestMethod]
	public void ScriptsConvertStringValues()
	{
		Check( """
			var culture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
			return System.Convert.ToBoolean("true") && System.Convert.ToInt32("42") == 42 && System.Convert.ToInt64("5000000000",culture) == 5000000000L && System.Convert.ToDouble("1,5",culture) == 1.5;
			""" );
	}

	/// <summary>
	/// Malformed text throws the same catchable exception as native conversion.
	/// </summary>
	[TestMethod]
	public void ScriptsCatchFormatErrors()
	{
		Check( """
			try
			{
			    System.Convert.FromBase64String("%%%");
			}
			catch (System.FormatException error)
			{
			    var wrapped = new System.FormatException("invalid payload", error);
			    return wrapped.InnerException == error && wrapped.Message == "invalid payload";
			}
			return false;
			""" );
	}

	/// <summary>
	/// An event completion source can succeed, cancel, or fault exactly once.
	/// </summary>
	[TestMethod]
	public void ScriptsCompleteEventsWithoutResults()
	{
		var succeed = Game.Scripting.CreateScript( """
			using System.Threading.Tasks;
			var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			source.TrySetResult();
			return source.Task;
			""" );
		var task = succeed.RunAndReturn<System.Threading.Tasks.Task>();
		Assert.IsNotNull( task, succeed.LastError?.Message );
		Assert.IsTrue( task.IsCompletedSuccessfully );

		var cancel = Game.Scripting.CreateScript( "return source.TrySetCanceled(token);" );
		var source = new System.Threading.Tasks.TaskCompletionSource();
		Assert.IsTrue( cancel.With( "source", source ).With( "token", new System.Threading.CancellationToken( true ) ).RunAndReturn<bool>(), cancel.LastError?.Message );
		Assert.IsTrue( source.Task.IsCanceled );

		source = new System.Threading.Tasks.TaskCompletionSource();
		var fail = Game.Scripting.CreateScript( "return source.TrySetException(error);" );
		var error = new System.FormatException();
		Assert.IsTrue( fail.With( "source", source ).With( "error", error ).RunAndReturn<bool>(), fail.LastError?.Message );
		Assert.AreSame( error, source.Task.Exception?.InnerException );
		Assert.IsFalse( fail.With( "source", source ).With( "error", error ).RunAndReturn<bool>() );
	}

	/// <summary>
	/// The factory runs only on the first read.
	/// </summary>
	[TestMethod]
	public void ScriptsInitializeLazyValuesOnce()
	{
		Check( """
			var calls = 0;
			System.Func<int> create = () => ++calls;
			var value = new System.Lazy<int>(create);
			var fresh = !value.IsValueCreated && calls == 0;
			var first = value.Value;
			return fresh && first == 1 && value.Value == first && value.IsValueCreated && calls == 1;
			""" );
	}

	/// <summary>
	/// Changing the offset preserves the instant and yields a UTC DateTime.
	/// </summary>
	[TestMethod]
	public void ScriptsConvertTimestampOffsets()
	{
		Check( """
			var instant = System.DateTimeOffset.FromUnixTimeSeconds(0);
			var shifted = instant.ToOffset(System.TimeSpan.FromHours(-5));
			return shifted.Offset.TotalHours == -5 && shifted.ToUnixTimeSeconds() == 0 && shifted.UtcDateTime.Hour == 0 && shifted.UtcDateTime.Kind == System.DateTimeKind.Utc;
			""" );
	}
}
