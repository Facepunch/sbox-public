using System;
using System.Linq;
using System.Threading;

namespace ReflectionTests;

[TestClass]
public class TypeRegistrationTest
{
	sealed class RegistrationAttribute : Attribute, ITypeAttribute
	{
		public Type TargetType { get; set; }
		public SynchronizationContext DuringReflection { get; } = SynchronizationContext.Current;
		public SynchronizationContext DuringCallback { get; private set; }

		public void TypeRegister()
		{
			DuringCallback = SynchronizationContext.Current;
			if ( DuringCallback is RegistrationContext context && TargetType == typeof( Outer ) )
				context.Library.AddTypes( [typeof( Inner )], true );
		}
	}

	sealed class RegistrationContext( Sandbox.Internal.TypeLibrary library ) : SynchronizationContext
	{
		public Sandbox.Internal.TypeLibrary Library => library;
	}

	[Registration] class Outer;
	[Registration] class Inner;
	[Registration] class Sibling;

	[TestMethod]
	public void NestedRegistrationKeepsTheRemainingCallbacks()
	{
		var library = new Sandbox.Internal.TypeLibrary();
		try
		{
			var context = new RegistrationContext( library );
			using var scope = Sandbox.Tasks.SyncContext.Scope( context );
			library.AddTypes( [typeof( Outer ), typeof( Sibling )], true );
			Assert.AreSame( context, SynchronizationContext.Current );
			foreach ( var type in new[] { library.GetType<Outer>(), library.GetType<Inner>(), library.GetType<Sibling>() } )
			{
				var attribute = type.OwnAttributes.OfType<RegistrationAttribute>().Single();
				Assert.IsNull( attribute.DuringReflection );
				Assert.AreSame( context, attribute.DuringCallback );
			}
		}
		finally { library.Dispose(); }
	}
}
