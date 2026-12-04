using Sandbox.Engine;
using Sandbox.Mounting;

#pragma warning disable CS0618 // Keep regression coverage for the obsolete preview API while it remains available.

namespace SceneTests;

[TestClass]
public class MountPreviewCancellationTests
{
	sealed class Loader : Sandbox.Mounting.ResourceLoader { }

	sealed class TestMount : BaseGameMount
	{
		public override string Ident => "preview-cancellation-test";
		public override string Title => Ident;
		public Loader Entry { get; } = new();
		public TestMount() => IsInstalled = true;
		protected override void Initialize( InitializeContext context ) { }
		protected override void Shutdown() { }
		protected override Task Mount( MountContext context )
		{
			context.Add( ResourceType.Model, "models/example.vmdl", Entry );
			IsMounted = true;
			return Task.CompletedTask;
		}
	}

	[TestMethod]
	public void ResetBeforeQueuedPreviewStartsAllowsRetryWithoutRemovingItsReplacement()
	{
		var context = new GlobalContext();
		using var scope = new GlobalContext.GlobalContextScope( context );
		var mount = new TestMount();
		Texture cancelled = null;
		Texture replacement = null;
		try
		{
			mount.MountInternal().GetAwaiter().GetResult();
			mount.EnsureResources();
			cancelled = MountUtility.GetPreviewTexture( mount.Entry );
			Assert.IsFalse( cancelled.IsLoaded );
			context.Reset();
			MountUtility.TickPreviewRenders();
			Assert.IsTrue( cancelled.IsLoaded, "Existing callers must not wait forever." );

			replacement = MountUtility.GetPreviewTexture( mount.Entry );
			Assert.AreNotSame( cancelled, replacement, "A cancelled placeholder must not poison the static cache." );
			Assert.IsFalse( replacement.IsLoaded );
			MountUtility.RemoveCancelledPreview( mount.Entry.Path, cancelled );
			Assert.AreSame( replacement, MountUtility.GetPreviewTexture( mount.Entry ), "Late cancellation must not remove a newer request." );
		}
		finally
		{
			MountUtility.FlushCache();
			cancelled?.Dispose();
			replacement?.Dispose();
			mount.ShutdownInternal();
			context.Shutdown();
		}
	}
}
