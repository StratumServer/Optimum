using System;
using System.Collections.Generic;
using Cairo;
using Xunit;

/// <summary>
/// With the libcairo compatibility backend allowed and automatic recording on, every new ImageSurface is a
/// managed-only recording surface. Reading a native handle (or an operation the recorder cannot keep) materializes
/// it into libcairo. From then on the surface and its contexts must behave exactly like plain libcairo ones.
/// Each test runs the same steps on a native surface built with automatic recording off and compares.
/// </summary>
[Collection("Cairo materialization metrics")]
public sealed class CairoManagedMaterializationParityTests
{
	const int W = 24, H = 16;

	static ImageSurface ManagedOnly ()
	{
		bool previous = Surface.AutomaticRecordingEnabled;
		Surface.ConfigureAutomaticRecording (true);
		try { return new ImageSurface (Format.Argb32, W, H); }
		finally { Surface.ConfigureAutomaticRecording (previous); }
	}

	static ImageSurface Native ()
	{
		bool previous = Surface.AutomaticRecordingEnabled;
		Surface.ConfigureAutomaticRecording (false);
		try { return new ImageSurface (Format.Argb32, W, H); }
		finally { Surface.ConfigureAutomaticRecording (previous); }
	}

	static void AssertSameState (Context expected, Context actual, string step)
	{
		Assert.True (expected.Status == actual.Status, $"{step}: status native {expected.Status}, managed {actual.Status}");
		Assert.True (expected.HasCurrentPoint == actual.HasCurrentPoint, $"{step}: has current point native {expected.HasCurrentPoint}, managed {actual.HasCurrentPoint}");
		if (expected.HasCurrentPoint) {
			Assert.Equal (expected.CurrentPoint.X, actual.CurrentPoint.X);
			Assert.Equal (expected.CurrentPoint.Y, actual.CurrentPoint.Y);
		}
		Matrix a = expected.Matrix, b = actual.Matrix;
		Assert.True (a.Xx == b.Xx && a.Yx == b.Yx && a.Xy == b.Xy && a.Yy == b.Yy && a.X0 == b.X0 && a.Y0 == b.Y0,
			$"{step}: matrix native ({a.Xx},{a.Yx},{a.Xy},{a.Yy},{a.X0},{a.Y0}), managed ({b.Xx},{b.Yx},{b.Xy},{b.Yy},{b.X0},{b.Y0})");
	}

	static byte[] NativePixels (Surface surface)
	{
		IntPtr handle = surface.Handle;
		NativeMethods.cairo_surface_flush (handle);
		IntPtr data = NativeMethods.cairo_image_surface_get_data (handle);
		int stride = NativeMethods.cairo_image_surface_get_stride (handle);
		var pixels = new byte[stride * H];
		System.Runtime.InteropServices.Marshal.Copy (data, pixels, 0, pixels.Length);
		return pixels;
	}

	static void AssertSamePixels (ImageSurface expected, ImageSurface actual, string step)
	{
		Assert.True (NativePixels (expected).AsSpan ().SequenceEqual (NativePixels (actual)), step + ": native pixels differ");
		Assert.True (expected.Data.AsSpan ().SequenceEqual (actual.Data), step + ": Data differs");
	}

	public static TheoryData<string> Sequences => new () { "subpath-line", "relcurve-without-point", "transform-move", "restore-without-save", "source-fill" };

	static void Run (string sequence, Context c)
	{
		switch (sequence) {
		case "subpath-line": c.NewSubPath (); c.LineTo (3, 4); break;
		case "relcurve-without-point": c.RelCurveTo (1, 2, 3, 4, 5, 6); break;
		case "transform-move": c.Translate (2, 3); c.Scale (2, 0.5); c.MoveTo (1.5, 1); break;
		case "restore-without-save": c.Restore (); break;
		case "source-fill": c.SetSourceRGBA (0.2, 0.6, 0.9, 0.75); c.Rectangle (2, 3, 9, 7); c.Fill (); break;
		}
	}

	[NativeCairoTheory]
	[MemberData (nameof (Sequences))]
	public void ContextKeepsLibcairoStateAfterItsHandleIsRead (string sequence)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		_ = expected.Handle;
		_ = actual.Handle;
		Run (sequence, expected);
		Run (sequence, actual);
		AssertSameState (expected, actual, sequence);
		AssertSamePixels (expectedSurface, actualSurface, sequence);
	}

	[NativeCairoFact]
	public void NewContextWorksOnASurfaceWhoseHandleWasRead ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		using (var expected = new Context (expectedSurface)) Run ("source-fill", expected);
		using (var actual = new Context (actualSurface)) Run ("source-fill", actual);
		AssertSamePixels (expectedSurface, actualSurface, "context after surface handle");
	}

	[NativeCairoFact]
	public void RecordedTransformAndPathSurviveMaterializationThroughTheSurface ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach (Context c in new[] { expected, actual }) { c.SetSourceRGBA (0.9, 0.3, 0.1, 1); c.Translate (3, 2); c.MoveTo (1, 1); }
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		AssertSameState (expected, actual, "after surface handle");
		foreach (Context c in new[] { expected, actual }) { c.LineTo (9, 1); c.LineTo (9, 8); c.ClosePath (); c.Fill (); }
		AssertSameState (expected, actual, "after fill");
		AssertSamePixels (expectedSurface, actualSurface, "transform and path");
	}

	[NativeCairoFact]
	public void TwoContextsKeepTheirOwnStateThroughMaterialization ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expectedA = new Context (expectedSurface);
		using var expectedB = new Context (expectedSurface);
		using var actualA = new Context (actualSurface);
		using var actualB = new Context (actualSurface);
		foreach ((Context a, Context b) in new[] { (expectedA, expectedB), (actualA, actualB) }) {
			a.Translate (10, 0);
			a.SetSourceRGBA (0, 0, 1, 1);
			b.SetSourceRGBA (1, 0, 0, 1);
			b.Rectangle (0, 0, 4, 4);
			b.Fill ();
		}
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		AssertSameState (expectedA, actualA, "context A");
		AssertSameState (expectedB, actualB, "context B");
		foreach (Context a in new[] { expectedA, actualA }) { a.Rectangle (0, 6, 4, 4); a.Fill (); }
		AssertSamePixels (expectedSurface, actualSurface, "two contexts");
	}

	[NativeCairoFact]
	public void ContextOnTheTargetWorksAfterTheOwnerIsMaterialized ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		Surface expectedTarget = expected.GetTarget ();
		Surface actualTarget = actual.GetTarget ();
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		using (var c = new Context (expectedTarget)) Run ("source-fill", c);
		using (var c = new Context (actualTarget)) Run ("source-fill", c);
		AssertSamePixels (expectedSurface, actualSurface, "context on target");
	}

	[NativeCairoFact]
	public void ContextOutlivingItsDisposedSurfaceKeepsDrawingAndReleasesThePixels ()
	{
		using ImageSurface expectedSurface = Native ();
		ImageSurface owner = ManagedOnly ();
		var actual = new Context (owner);
		using (var expected = new Context (expectedSurface)) Run ("source-fill", expected);
		owner.Dispose ();
		_ = actual.Handle;
		Run ("source-fill", actual);
		Assert.Equal (Status.Success, actual.Status);
		using (Surface target = actual.GetTarget ())
			Assert.True (NativePixels (expectedSurface).AsSpan ().SequenceEqual (NativePixels (target)), "pixels after the owner was disposed");
		Assert.False (owner.ManagedPixelPinReleased);
		actual.Dispose ();
		Assert.True (owner.ManagedPixelPinReleased);
	}

	[NativeCairoFact]
	public void DataReadsTheRecordedDrawingAfterMaterialization ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using (var c = new Context (expectedSurface)) Run ("source-fill", c);
		using (var c = new Context (actualSurface)) Run ("source-fill", c);
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		Assert.True (expectedSurface.Data.AsSpan ().SequenceEqual (actualSurface.Data), "Data after materialization");
		AssertSamePixels (expectedSurface, actualSurface, "recorded drawing");
	}

	[NativeCairoFact]
	public void SurfaceFlushDirtyPngAndFinishMatchLibcairoAfterMaterialization ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		Run ("source-fill", expected);
		Run ("source-fill", actual);
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		foreach (ImageSurface s in new[] { expectedSurface, actualSurface }) { s.Flush (); s.MarkDirty (); }
		foreach (Context c in new[] { expected, actual }) { c.SetSourceRGBA (0.1, 0.8, 0.2, 0.5); c.Rectangle (8, 1, 6, 12); c.Fill (); }
		AssertSamePixels (expectedSurface, actualSurface, "after flush and mark dirty");
		string dir = System.IO.Path.Combine (System.IO.Path.GetTempPath (), "optimum-materialize-" + Guid.NewGuid ().ToString ("N"));
		System.IO.Directory.CreateDirectory (dir);
		try {
			expectedSurface.WriteToPng (System.IO.Path.Combine (dir, "expected.png"));
			actualSurface.WriteToPng (System.IO.Path.Combine (dir, "actual.png"));
			Assert.True (System.IO.File.ReadAllBytes (System.IO.Path.Combine (dir, "expected.png")).AsSpan ().SequenceEqual (System.IO.File.ReadAllBytes (System.IO.Path.Combine (dir, "actual.png"))), "PNG bytes differ");
		} finally { System.IO.Directory.Delete (dir, true); }
		byte[] beforeFinish = expectedSurface.Data;
		Assert.Equal (expectedSurface.Finish (), actualSurface.Finish ());
		Assert.Equal (expected.Status, actual.Status);
		Assert.True (beforeFinish.AsSpan ().SequenceEqual (actualSurface.Data), "Data after finish");
	}

	[NativeCairoFact]
	public void OpenGroupSurvivesMaterialization ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach (Context c in new[] { expected, actual }) {
			c.SetSourceRGBA (0.3, 0.3, 0.9, 1); c.Rectangle (0, 0, 10, 10); c.Fill ();
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (4, 4, 10, 8); c.Fill ();
		}
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		AssertSameState (expected, actual, "inside the group");
		foreach (Context c in new[] { expected, actual }) {
			c.Rectangle (12, 2, 6, 6); c.Fill ();
			c.PopGroupToSource ();
			c.PaintWithAlpha (0.5);
		}
		AssertSameState (expected, actual, "after the group");
		AssertSamePixels (expectedSurface, actualSurface, "open group");
	}
	[NativeCairoFact]
	public void NestedOpenGroupsSurviveMaterialization ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach (Context c in new[] { expected, actual }) {
			c.SetSourceRGBA (0.3, 0.3, 0.9, 1); c.Rectangle (0, 0, 10, 10); c.Fill ();
			c.PushGroup ();
			c.Translate (2, 1);
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (4, 4, 10, 8); c.Fill ();
			c.PushGroup (Content.ColorAlpha);
			c.SetSourceRGBA (0.1, 0.8, 0.2, 0.8); c.Rectangle (1, 6, 6, 6); c.Fill ();
		}
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		AssertSameState (expected, actual, "inside the inner group");
		foreach (Context c in new[] { expected, actual }) {
			c.Rectangle (14, 0, 4, 4); c.Fill ();
			c.PopGroupToSource ();
			c.PaintWithAlpha (0.5);
			c.Rectangle (0, 10, 5, 5); c.Fill ();
			c.PopGroupToSource ();
			c.Paint ();
		}
		AssertSameState (expected, actual, "after both groups");
		AssertSamePixels (expectedSurface, actualSurface, "nested groups");
	}

	[NativeCairoFact]
	public void PoppedGroupPatternWorksAfterMaterialization ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach (Context c in new[] { expected, actual }) {
			c.Scale (1.5, 1);
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.6, 0.1, 1); c.Rectangle (2, 2, 8, 6); c.Fill ();
		}
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		foreach (Context c in new[] { expected, actual }) {
			using Pattern pattern = c.PopGroup ();
			c.SetSource (pattern);
			c.PaintWithAlpha (0.75);
		}
		AssertSameState (expected, actual, "after PopGroup");
		AssertSamePixels (expectedSurface, actualSurface, "popped group pattern");
	}

	public static TheoryData<string> InsideGroupTriggers => new () { "context-handle", "group-target-handle" };

	[NativeCairoTheory]
	[MemberData (nameof (InsideGroupTriggers))]
	public void MaterializingFromInsideAnOpenGroupKeepsTheGroup (string trigger)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach (Context c in new[] { expected, actual }) {
			c.SetSourceRGBA (0.3, 0.3, 0.9, 1); c.Rectangle (0, 0, 10, 10); c.Fill ();
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (4, 4, 10, 8); c.Fill ();
			if (trigger == "context-handle") _ = c.Handle;
			else using (Surface target = c.GetGroupTarget ()) _ = target.Handle;
		}
		AssertSameState (expected, actual, trigger + " inside the group");
		foreach (Context c in new[] { expected, actual }) {
			c.Rectangle (12, 2, 6, 6); c.Fill ();
			c.PopGroupToSource ();
			c.PaintWithAlpha (0.5);
		}
		AssertSameState (expected, actual, trigger + " after the group");
		AssertSamePixels (expectedSurface, actualSurface, trigger);
	}
	public static TheoryData<Content> GroupContents => new () { Content.ColorAlpha, Content.Color, Content.Alpha };

	[NativeCairoTheory]
	[MemberData (nameof (GroupContents))]
	public void ClippedSavedStateAndGroupContentSurviveMaterialization (Content content)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach (Context c in new[] { expected, actual }) {
			c.SetSourceRGBA (0.3, 0.3, 0.9, 1); c.Paint ();
			c.Save ();
			c.Rectangle (2, 1, 15, 11); c.Clip ();
			c.Translate (1, 2);
			c.PushGroup (content);
			c.SetSourceRGBA (0.9, 0.2, 0.1, 0.7); c.Rectangle (0, 0, 12, 8); c.Fill ();
		}
		_ = expectedSurface.Handle;
		_ = actualSurface.Handle;
		AssertSameState (expected, actual, content + " inside the group");
		foreach (Context c in new[] { expected, actual }) {
			c.Rectangle (10, 6, 9, 9); c.Fill ();
			c.PopGroupToSource ();
			c.Paint ();
			c.Restore ();
			c.SetSourceRGBA (0.1, 0.9, 0.1, 1); c.Rectangle (18, 12, 6, 4); c.Fill ();
		}
		AssertSameState (expected, actual, content + " after Restore");
		AssertSamePixels (expectedSurface, actualSurface, content + " clipped group");
	}
	static byte[] SurfacePixels (Surface surface)
	{
		var image = Assert.IsAssignableFrom<ImageSurface> (surface);
		IntPtr handle = surface.Handle;
		NativeMethods.cairo_surface_flush (handle);
		var pixels = new byte[image.Stride * image.Height];
		System.Runtime.InteropServices.Marshal.Copy (image.DataPtr, pixels, 0, pixels.Length);
		Assert.True (pixels.AsSpan ().SequenceEqual (image.Data), "DataPtr and Data differ");
		return pixels;
	}

	[NativeCairoFact]
	public void DrawingThroughTheGroupTargetAfterMaterializationLandsInTheGroup ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		var targetPixels = new byte[2][];
		int i = 0;
		foreach (Context c in new[] { expected, actual }) {
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (4, 4, 10, 8); c.Fill ();
			using (Surface target = c.GetGroupTarget ()) {
				_ = target.Handle;
				using (var other = new Context (target)) { other.SetSourceRGBA (0, 1, 0, 1); other.Rectangle (0, 0, 3, 3); other.Fill (); }
				var image = (ImageSurface)target;
				Assert.Equal (expectedSurface.Width, image.Width);
				targetPixels[i++] = SurfacePixels (target);
			}
			c.PopGroupToSource ();
			c.Paint ();
		}
		Assert.True (targetPixels[0].AsSpan ().SequenceEqual (targetPixels[1]), "group target pixels differ");
		AssertSameState (expected, actual, "after the group");
		AssertSamePixels (expectedSurface, actualSurface, "group target drawing");
	}

	[NativeCairoFact]
	public void ContextOnTheGroupTargetBeforeMaterializationKeepsDrawingIntoTheGroup ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach ((Context c, ImageSurface surface) in new[] { (expected, expectedSurface), (actual, actualSurface) }) {
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (4, 4, 10, 8); c.Fill ();
			using Surface target = c.GetGroupTarget ();
			using var other = new Context (target);
			other.Translate (2, 1);
			other.SetSourceRGBA (0, 0, 1, 0.5); other.Rectangle (0, 0, 5, 5); other.Fill ();
			_ = surface.Handle;
			other.Rectangle (8, 8, 4, 4); other.Fill ();
			c.PopGroupToSource ();
			c.Paint ();
			Assert.Equal (Status.Success, other.Status);
		}
		AssertSamePixels (expectedSurface, actualSurface, "context on the group target");
	}

	[NativeCairoFact]
	public void GroupTargetsOfNestedGroupsFollowMaterialization ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach ((Context c, ImageSurface surface) in new[] { (expected, expectedSurface), (actual, actualSurface) }) {
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (4, 4, 10, 8); c.Fill ();
			using Surface outer = c.GetGroupTarget ();
			c.PushGroup ();
			c.SetSourceRGBA (0.1, 0.2, 0.9, 1); c.Rectangle (0, 0, 6, 6); c.Fill ();
			using Surface inner = c.GetGroupTarget ();
			_ = surface.Handle;
			using (var o = new Context (outer)) { o.SetSourceRGBA (1, 1, 0, 1); o.Rectangle (16, 0, 4, 4); o.Fill (); }
			using (var n = new Context (inner)) { n.SetSourceRGBA (0, 1, 1, 1); n.Rectangle (16, 8, 4, 4); n.Fill (); }
			c.PopGroupToSource (); c.Paint ();
			c.PopGroupToSource (); c.Paint ();
		}
		AssertSamePixels (expectedSurface, actualSurface, "nested group targets");
	}

	[NativeCairoFact]
	public void DrawingThroughAGroupTargetAfterPopGroupChangesThePoppedPattern ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		foreach ((Context c, ImageSurface surface) in new[] { (expected, expectedSurface), (actual, actualSurface) }) {
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (4, 4, 10, 8); c.Fill ();
			using Surface target = c.GetGroupTarget ();
			_ = surface.Handle;
			using Pattern pattern = c.PopGroup ();
			using (var o = new Context (target)) { o.SetSourceRGBA (0, 1, 0, 1); o.Rectangle (0, 0, 6, 6); o.Fill (); }
			c.SetSource (pattern);
			c.Paint ();
		}
		AssertSamePixels (expectedSurface, actualSurface, "group target after PopGroup");
	}

	[NativeCairoTheory]
	[InlineData (true)]
	[InlineData (false)]
	public void GroupTargetAndContextDisposeInEitherOrder (bool targetFirst)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		foreach (ImageSurface surface in new[] { expectedSurface, actualSurface }) {
			var c = new Context (surface);
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (4, 4, 10, 8); c.Fill ();
			Surface target = c.GetGroupTarget ();
			_ = surface.Handle;
			using (var o = new Context (target)) { o.SetSourceRGBA (0, 1, 0, 1); o.Rectangle (0, 0, 6, 6); o.Fill (); }
			if (targetFirst) { target.Dispose (); c.PopGroupToSource (); c.Paint (); c.Dispose (); }
			else { c.PopGroupToSource (); c.Paint (); c.Dispose (); Assert.Equal (Status.Success, target.Status); target.Dispose (); }
		}
		AssertSamePixels (expectedSurface, actualSurface, "dispose order " + targetFirst);
	}
	[NativeCairoTheory]
	[InlineData (false)]
	[InlineData (true)]
	public void ClippedGroupTargetMatchesLibcairoAfterMaterialization (bool contextBeforeMaterialization)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		var shapes = new (int Width, int Height, int Stride, PointD Offset, byte[] Pixels)[2];
		int i = 0;
		foreach ((Context c, ImageSurface surface) in new[] { (expected, expectedSurface), (actual, actualSurface) }) {
			c.Rectangle (3, 2, 14, 9); c.Clip ();
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.2, 0.1, 1); c.Rectangle (0, 0, 12, 8); c.Fill ();
			using Surface target = c.GetGroupTarget ();
			Context other = contextBeforeMaterialization ? new Context (target) : null;
			other?.SetSourceRGBA (0, 0, 1, 0.5);
			other?.Rectangle (1, 1, 6, 6);
			other?.Fill ();
			_ = surface.Handle;
			other ??= new Context (target);
			other.SetSourceRGBA (0, 1, 0, 1); other.Rectangle (10, 6, 9, 9); other.Fill ();
			other.Dispose ();
			var image = (ImageSurface)target;
			shapes[i++] = (image.Width, image.Height, image.Stride, target.DeviceOffset, SurfacePixels (target));
			c.PopGroupToSource ();
			c.Paint ();
		}
		Assert.Equal ((shapes[0].Width, shapes[0].Height, shapes[0].Stride), (shapes[1].Width, shapes[1].Height, shapes[1].Stride));
		Assert.Equal (shapes[0].Offset.X, shapes[1].Offset.X); Assert.Equal (shapes[0].Offset.Y, shapes[1].Offset.Y);
		Assert.True (shapes[0].Pixels.AsSpan ().SequenceEqual (shapes[1].Pixels), "clipped group target pixels differ");
		AssertSamePixels (expectedSurface, actualSurface, "clipped group target");
	}

	static object RecordingLock (Surface surface) =>
		typeof (Surface).GetField ("recordingSync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue (surface)!;

	// Materialization locks the owner and then each alias it switches to libcairo, so an alias must never hold its
	// own lock while it waits for its owner: Handle and context creation on an alias forward first.
	[NativeCairoTheory]
	[InlineData ("handle")]
	[InlineData ("context")]
	public void AliasDoesNotHoldItsLockWhileWaitingForTheOwner (string operation)
	{
		using ImageSurface surface = ManagedOnly ();
		using var owner = new Context (surface);
		owner.PushGroup ();
		using Surface alias = owner.GetGroupTarget ();
		Surface groupTarget = alias.ManagedRecordingOwner;
		object ownerLock = RecordingLock (groupTarget), aliasLock = RecordingLock (alias);
		using var held = new System.Threading.ManualResetEventSlim ();
		using var release = new System.Threading.ManualResetEventSlim ();
		bool aliasLockFree = false;
		var holder = new System.Threading.Thread (() => {
			lock (ownerLock) {
				held.Set ();
				// Wait until the test thread is inside the alias operation and blocked on the owner.
				System.Threading.Thread.Sleep (300);
				aliasLockFree = System.Threading.Monitor.TryEnter (aliasLock, 0);
				if (aliasLockFree) System.Threading.Monitor.Exit (aliasLock);
			}
			release.Set ();
		});
		holder.Start ();
		held.Wait ();
		if (operation == "handle") _ = alias.Handle;
		else using (var c = new Context (alias)) c.Paint ();
		release.Wait ();
		holder.Join ();
		Assert.True (aliasLockFree, "the alias held its own lock while waiting for its owner");
		owner.PopGroupToSource ();
		owner.Paint ();
	}

	[NativeCairoFact]
	public void ContextOnAGroupTargetWithItsOwnOpenGroupSurvivesMaterialization ()
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using var expected = new Context (expectedSurface);
		using var actual = new Context (actualSurface);
		Surface expectedTarget = null, actualTarget = null;
		Context expectedInner = null, actualInner = null;
		try {
			foreach (bool native in new[] { true, false }) {
				Context c = native ? expected : actual;
				c.SetSourceRGBA (0.2, 0.4, 0.9, 1); c.Rectangle (0, 0, 12, 12); c.Fill ();
				c.PushGroup ();
				Surface target = c.GetGroupTarget ();
				var inner = new Context (target);
				inner.SetSourceRGBA (0.9, 0.1, 0.1, 1); inner.Rectangle (2, 2, 8, 8); inner.Fill ();
				inner.PushGroup ();
				inner.SetSourceRGBA (0.1, 0.9, 0.1, 1); inner.Rectangle (6, 4, 10, 8); inner.Fill ();
				if (native) { expectedTarget = target; expectedInner = inner; } else { actualTarget = target; actualInner = inner; }
			}
			_ = expectedSurface.Handle;
			_ = actualSurface.Handle;
			AssertSameState (expectedInner, actualInner, "inner inside its group");
			foreach (bool native in new[] { true, false }) {
				Context inner = native ? expectedInner : actualInner, c = native ? expected : actual;
				inner.Rectangle (14, 2, 4, 4); inner.Fill ();
				inner.PopGroupToSource (); inner.PaintWithAlpha (0.6);
				c.PopGroupToSource (); c.PaintWithAlpha (0.5);
			}
			AssertSameState (expectedInner, actualInner, "inner after its group");
			AssertSamePixels (expectedSurface, actualSurface, "group target context with its own group");
		} finally {
			expectedInner?.Dispose (); actualInner?.Dispose (); expectedTarget?.Dispose (); actualTarget?.Dispose ();
		}
	}
	public static TheoryData<string> NestedContextTriggers => new () { "surface", "outer-handle", "inner-handle", "deep-handle", "outer-group-target-handle", "inner-group-target-handle" };

	[NativeCairoTheory]
	[MemberData (nameof (NestedContextTriggers))]
	public void ContextsOnGroupTargetsThreeLevelsDeepSurviveMaterialization (string trigger)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		var owned = new List<IDisposable> ();
		var contexts = new Dictionary<bool, (Context Outer, Context Inner, Context Deep)> ();
		try {
			foreach (bool native in new[] { true, false }) {
				ImageSurface surface = native ? expectedSurface : actualSurface;
				var c = new Context (surface); owned.Add (c);
				c.SetSourceRGBA (0.2, 0.4, 0.9, 1); c.Rectangle (0, 0, 12, 12); c.Fill ();
				c.PushGroup ();
				c.SetSourceRGBA (0.6, 0.6, 0.1, 1); c.Rectangle (8, 0, 8, 6); c.Fill ();
				Surface outerTarget = c.GetGroupTarget (); owned.Add (outerTarget);
				var inner = new Context (outerTarget); owned.Add (inner);
				inner.Translate (1, 1);
				inner.SetSourceRGBA (0.9, 0.1, 0.1, 1); inner.Rectangle (2, 2, 8, 8); inner.Fill ();
				inner.PushGroup ();
				inner.SetSourceRGBA (0.1, 0.9, 0.1, 1); inner.Rectangle (6, 4, 10, 8); inner.Fill ();
				Surface innerTarget = inner.GetGroupTarget (); owned.Add (innerTarget);
				var deep = new Context (innerTarget); owned.Add (deep);
				deep.SetSourceRGBA (0.1, 0.1, 0.9, 0.8); deep.Rectangle (0, 8, 6, 6); deep.Fill ();
				deep.PushGroup (Content.ColorAlpha);
				deep.SetSourceRGBA (0.9, 0.5, 0.1, 1); deep.Rectangle (12, 8, 8, 6); deep.Fill ();
				contexts[native] = (c, inner, deep);
				switch (trigger) {
				case "surface": _ = surface.Handle; break;
				case "outer-handle": _ = c.Handle; break;
				case "inner-handle": _ = inner.Handle; break;
				case "deep-handle": _ = deep.Handle; break;
				case "outer-group-target-handle": using (Surface t = c.GetGroupTarget ()) _ = t.Handle; break;
				case "inner-group-target-handle": using (Surface t = inner.GetGroupTarget ()) _ = t.Handle; break;
				}
			}
			AssertSameState (contexts[true].Deep, contexts[false].Deep, trigger + ": deep inside its group");
			AssertSameState (contexts[true].Inner, contexts[false].Inner, trigger + ": inner inside its group");
			AssertSameState (contexts[true].Outer, contexts[false].Outer, trigger + ": outer inside its group");
			foreach (bool native in new[] { true, false }) {
				(Context c, Context inner, Context deep) = contexts[native];
				deep.Rectangle (2, 12, 4, 3); deep.Fill ();
				deep.PopGroupToSource (); deep.PaintWithAlpha (0.7);
				inner.Rectangle (14, 2, 4, 4); inner.Fill ();
				inner.PopGroupToSource (); inner.PaintWithAlpha (0.6);
				c.PopGroupToSource (); c.PaintWithAlpha (0.5);
			}
			AssertSameState (contexts[true].Deep, contexts[false].Deep, trigger + ": deep after");
			AssertSameState (contexts[true].Inner, contexts[false].Inner, trigger + ": inner after");
			AssertSameState (contexts[true].Outer, contexts[false].Outer, trigger + ": outer after");
			AssertSamePixels (expectedSurface, actualSurface, trigger + ": three levels");
		} finally {
			for (int i = owned.Count - 1; i >= 0; i--) owned[i].Dispose ();
		}
	}
	public static TheoryData<string> OtherUses => new () { "source-alias-on-other-surface", "context-on-base-alias-with-group" };

	[NativeCairoTheory]
	[MemberData (nameof (OtherUses))]
	public void OtherUsesAroundMaterializationStayExact (string probe)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using ImageSurface expectedOther = Native ();
		using ImageSurface actualOther = ManagedOnly ();
		var owned = new List<IDisposable> ();
		try {
			foreach (bool native in new[] { true, false }) {
				ImageSurface surface = native ? expectedSurface : actualSurface;
				ImageSurface otherSurface = native ? expectedOther : actualOther;
				var c = new Context (surface); owned.Add (c);
				c.SetSourceRGBA (0.2, 0.4, 0.9, 1); c.Rectangle (0, 0, 12, 12); c.Fill ();
				switch (probe) {
				case "source-alias-on-other-surface": {
					c.PushGroup ();
					c.SetSourceRGBA (0.9, 0.1, 0.1, 1); c.Rectangle (2, 2, 8, 8); c.Fill ();
					Surface t = c.GetGroupTarget (); owned.Add (t);
					var o = new Context (otherSurface); owned.Add (o);
					o.SetSourceSurface (t, 0, 0); o.PaintWithAlpha (0.5);
					_ = surface.Handle;
					c.Rectangle (14, 8, 6, 6); c.Fill ();
					o.SetSourceSurface (t, 0, 0); o.PaintWithAlpha (0.5);
					c.PopGroupToSource (); c.Paint ();
					break;
				}
				case "context-on-base-alias-with-group": {
					Surface t = c.GetTarget (); owned.Add (t);
					var o = new Context (t); owned.Add (o);
					o.PushGroup ();
					o.SetSourceRGBA (0, 1, 0, 1); o.Rectangle (3, 3, 9, 9); o.Fill ();
					_ = surface.Handle;
					o.Rectangle (14, 8, 6, 6); o.Fill ();
					o.PopGroupToSource (); o.PaintWithAlpha (0.5);
					break;
				}
				}
			}
			AssertSamePixels (expectedSurface, actualSurface, probe);
			AssertSamePixels (expectedOther, actualOther, probe + " other surface");
		} finally {
			for (int i = owned.Count - 1; i >= 0; i--) owned[i].Dispose ();
		}
	}

	public static TheoryData<string> PoppedPatternUses => new () {
		"same-context", "other-materialized-surface", "other-managed-surface-after-native-use", "group-target-disposed",
		"draw-on-target-between-paint-and-materialize", "matrix-extend-filter", "matrix-changed-after-set-source", "source-surface-disposed",
		"live-after-native-use", "source-disposed-after-native-use", "open-group-target-pattern", "source-handle-read-then-managed-use" };

	// A pattern popped from a managed group before the surface moved to libcairo keeps working afterwards, on its own
	// context and on others, and it keeps following later drawing on the group target, as a libcairo pattern does.
	[NativeCairoTheory]
	[MemberData (nameof (PoppedPatternUses))]
	public void PoppedGroupPatternTakenBeforeMaterializationWorksAfterIt (string use)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		using ImageSurface expectedOther = Native ();
		using ImageSurface actualOther = ManagedOnly ();
		var owned = new List<IDisposable> ();
		try {
			foreach (bool native in new[] { true, false }) {
				ImageSurface surface = native ? expectedSurface : actualSurface;
				ImageSurface otherSurface = native ? expectedOther : actualOther;
				var c = new Context (surface); owned.Add (c);
				c.SetSourceRGBA (0.2, 0.4, 0.9, 1); c.Rectangle (0, 0, 12, 12); c.Fill ();
				c.PushGroup ();
				c.SetSourceRGBA (0.9, 0.1, 0.1, 1); c.Rectangle (2, 2, 8, 8); c.Fill ();
				Surface t = c.GetGroupTarget (); owned.Add (t);
				Pattern pattern = c.PopGroup (); owned.Add (pattern);
				var o = new Context (t); owned.Add (o);
				o.SetSourceRGBA (0, 1, 0, 1); o.Rectangle (0, 0, 5, 5); o.Fill ();
				switch (use) {
				case "same-context":
					c.SetSource (pattern); c.PaintWithAlpha (0.5);
					_ = surface.Handle;
					o.Rectangle (14, 8, 6, 6); o.Fill ();
					c.SetSource (pattern); c.PaintWithAlpha (0.5);
					break;
				case "other-materialized-surface": {
					_ = surface.Handle;
					_ = otherSurface.Handle;
					var other = new Context (otherSurface); owned.Add (other);
					o.Rectangle (14, 8, 6, 6); o.Fill ();
					other.SetSource (pattern); other.Paint ();
					break;
				}
				case "other-managed-surface-after-native-use": {
					_ = surface.Handle;
					c.SetSource (pattern); c.PaintWithAlpha (0.5);
					o.Rectangle (14, 8, 6, 6); o.Fill ();
					var other = new Context (otherSurface); owned.Add (other);
					other.SetSource (pattern); other.Paint ();
					break;
				}
				case "group-target-disposed":
					owned.Remove (o); o.Dispose ();
					owned.Remove (t); t.Dispose ();
					_ = surface.Handle;
					c.SetSource (pattern); c.Paint ();
					break;
				case "draw-on-target-between-paint-and-materialize":
					c.SetSource (pattern); c.PaintWithAlpha (0.5);
					o.Rectangle (14, 8, 6, 6); o.Fill ();
					_ = surface.Handle;
					c.Rectangle (12, 0, 12, 16); c.Fill ();
					break;
				case "matrix-extend-filter":
					pattern.Extend = Extend.Repeat;
					((SurfacePattern)pattern).Filter = Filter.Nearest;
					pattern.Matrix = new Matrix (0.5, 0, 0, 0.75, -3, -2);
					_ = surface.Handle;
					c.SetSource (pattern); c.Paint ();
					break;
				case "matrix-changed-after-set-source":
					_ = surface.Handle;
					c.SetSource (pattern);
					pattern.Matrix = new Matrix (1, 0, 0, 1, -4, -1);
					pattern.Extend = Extend.Reflect;
					c.Paint ();
					break;
				case "source-surface-disposed": {
					ImageSurface source = native ? Native () : ManagedOnly ();
					using (var s = new Context (source)) { s.SetSourceRGBA (1, 0.5, 0, 1); s.Rectangle (4, 4, 9, 6); s.Fill (); }
					var sourcePattern = new SurfacePattern (source); owned.Add (sourcePattern);
					source.Dispose ();
					_ = surface.Handle;
					c.SetSource (sourcePattern); c.PaintWithAlpha (0.75);
					break;
				}
				case "live-after-native-use":
					// The libcairo pattern shares the group surface: drawing on it after the first paint shows in the next.
					_ = surface.Handle;
					c.SetSource (pattern); c.PaintWithAlpha (0.5);
					o.Rectangle (14, 8, 6, 6); o.Fill ();
					c.PaintWithAlpha (0.5);
					break;
				case "source-disposed-after-native-use": {
					ImageSurface source = native ? Native () : ManagedOnly ();
					using (var s = new Context (source)) { s.SetSourceRGBA (1, 0.5, 0, 1); s.Rectangle (4, 4, 9, 6); s.Fill (); }
					var sourcePattern = new SurfacePattern (source); owned.Add (sourcePattern);
					_ = surface.Handle;
					c.SetSource (sourcePattern); c.PaintWithAlpha (0.5);
					source.Dispose ();
					GC.Collect (); GC.WaitForPendingFinalizers (); GC.Collect ();
					c.Translate (3, 2);
					c.SetSource (sourcePattern); c.PaintWithAlpha (0.5);
					break;
				}
				case "source-handle-read-then-managed-use": {
					// A managed context reading a pattern whose source surface already moved to libcairo.
					ImageSurface source = native ? Native () : ManagedOnly ();
					owned.Add (source);
					var s = new Context (source); owned.Add (s);
					s.SetSourceRGBA (1, 0.5, 0, 1); s.Rectangle (4, 4, 9, 6); s.Fill ();
					var sourcePattern = new SurfacePattern (source); owned.Add (sourcePattern);
					_ = source.Handle;
					var other = new Context (otherSurface); owned.Add (other);
					other.SetSource (sourcePattern); other.PaintWithAlpha (0.75);
					s.Rectangle (14, 2, 6, 6); s.Fill ();
					other.SetSource (sourcePattern); other.PaintWithAlpha (0.75);
					break;
				}
				case "open-group-target-pattern": {
					c.PushGroup ();
					c.SetSourceRGBA (0.1, 0.8, 0.3, 1); c.Rectangle (6, 1, 10, 9); c.Fill ();
					Surface groupTarget = c.GetGroupTarget (); owned.Add (groupTarget);
					var groupPattern = new SurfacePattern (groupTarget); owned.Add (groupPattern);
					_ = surface.Handle;
					_ = otherSurface.Handle;
					c.Rectangle (16, 10, 4, 4); c.Fill ();
					var other = new Context (otherSurface); owned.Add (other);
					other.SetSource (groupPattern); other.Paint ();
					c.PopGroupToSource (); c.PaintWithAlpha (0.5);
					break;
				}
				}
			}
			// Read the other surfaces through Data first: a managed consumer of a pattern whose source moved to libcairo.
			Assert.True (expectedOther.Data.AsSpan ().SequenceEqual (actualOther.Data), use + ": other surface Data before any handle read");
			AssertSamePixels (expectedSurface, actualSurface, use);
			AssertSamePixels (expectedOther, actualOther, use + " other surface");
		} finally {
			for (int i = owned.Count - 1; i >= 0; i--) owned[i].Dispose ();
		}
	}


	[NativeCairoFact]
	public void FinishedMaterializedSurfaceLatchesSurfaceFinishedOnMarkDirty ()
	{
		using ImageSurface expected = Native ();
		using ImageSurface actual = ManagedOnly ();
		_ = expected.Handle;
		_ = actual.Handle;
		Assert.Equal (Status.Success, expected.Finish ());
		Assert.Equal (Status.Success, actual.Finish ());
		Assert.Equal (expected.Status, actual.Status);
		expected.MarkDirty ();
		actual.MarkDirty ();
		Assert.Equal (Status.SurfaceFinished, actual.Status);
		Assert.Equal (expected.Status, actual.Status);
	}

	public static TheoryData<string> GetTargetInGroupCases => new () { "no-materialize", "materialize-while-open", "nested-groups", "group-target-and-target" };

	// cairo_get_target is the surface the context was created on, also while a group is open; drawing through it
	// lands on that surface, not in the group.
	[NativeCairoTheory]
	[MemberData (nameof (GetTargetInGroupCases))]
	public void GetTargetInsideAGroupIsTheSurfaceTheContextWasCreatedOn (string use)
	{
		using ImageSurface expectedSurface = Native ();
		using ImageSurface actualSurface = ManagedOnly ();
		var owned = new List<IDisposable> ();
		var contexts = new List<Context> ();
		try {
			foreach (bool native in new[] { true, false }) {
				ImageSurface surface = native ? expectedSurface : actualSurface;
				var c = new Context (surface); owned.Add (c); contexts.Add (c);
				c.SetSourceRGBA (0.2, 0.4, 0.9, 1); c.Rectangle (0, 0, 12, 12); c.Fill ();
				c.PushGroup ();
				c.SetSourceRGBA (0.9, 0.1, 0.1, 1); c.Rectangle (2, 2, 8, 8); c.Fill ();
				if (use == "nested-groups") {
					c.PushGroup ();
					c.SetSourceRGBA (0.6, 0.1, 0.9, 1); c.Rectangle (8, 4, 8, 8); c.Fill ();
				}
				Surface t = c.GetTarget (); owned.Add (t);
				Assert.Equal (W, ((ImageSurface)t).Width);
				Assert.Equal (H, ((ImageSurface)t).Height);
				var o = new Context (t); owned.Add (o);
				o.SetSourceRGBA (0, 1, 0, 1); o.Rectangle (14, 0, 6, 6); o.Fill ();
				if (use == "materialize-while-open") _ = surface.Handle;
				if (use == "group-target-and-target") {
					Surface g = c.GetGroupTarget (); owned.Add (g);
					var inGroup = new Context (g); owned.Add (inGroup);
					inGroup.SetSourceRGBA (1, 1, 0, 1); inGroup.Rectangle (4, 9, 6, 6); inGroup.Fill ();
				}
				o.Rectangle (14, 8, 6, 6); o.Fill ();
				if (use == "nested-groups") { c.PopGroupToSource (); c.PaintWithAlpha (0.75); }
				c.PopGroupToSource (); c.PaintWithAlpha (0.5);
			}
			AssertSameState (contexts[0], contexts[1], use + " after the pops");
			AssertSamePixels (expectedSurface, actualSurface, use);
		} finally {
			for (int i = owned.Count - 1; i >= 0; i--) owned[i].Dispose ();
		}
	}

	// Managed-only, so it also runs without libcairo (deny lane): drawing through GetTarget () while a group is open
	// lands on the surface underneath the group, exactly like drawing it there before pushing the group.
	[Fact]
	public void GetTargetInsideAManagedGroupDrawsOnTheSurfaceUnderTheGroup ()
	{
		using ImageSurface expected = ManagedOnly ();
		using ImageSurface actual = ManagedOnly ();
		using (var c = new Context (expected)) {
			c.SetSourceRGBA (0.2, 0.4, 0.9, 1); c.Rectangle (0, 0, 12, 12); c.Fill ();
			c.SetSourceRGBA (0, 1, 0, 1); c.Rectangle (6, 0, 10, 6); c.Fill ();
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.1, 0.1, 1); c.Rectangle (2, 2, 8, 8); c.Fill ();
			c.PopGroupToSource (); c.PaintWithAlpha (0.5);
		}
		using (var c = new Context (actual)) {
			c.SetSourceRGBA (0.2, 0.4, 0.9, 1); c.Rectangle (0, 0, 12, 12); c.Fill ();
			c.PushGroup ();
			c.SetSourceRGBA (0.9, 0.1, 0.1, 1); c.Rectangle (2, 2, 8, 8); c.Fill ();
			using (Surface target = c.GetTarget ())
			using (var o = new Context (target)) {
				Assert.Equal (W, ((ImageSurface)target).Width);
				o.SetSourceRGBA (0, 1, 0, 1); o.Rectangle (6, 0, 10, 6); o.Fill ();
			}
			c.PopGroupToSource (); c.PaintWithAlpha (0.5);
		}
		Assert.True (expected.Data.AsSpan ().SequenceEqual (actual.Data), "drawing through GetTarget inside a group differs from drawing on the surface");
	}
}
