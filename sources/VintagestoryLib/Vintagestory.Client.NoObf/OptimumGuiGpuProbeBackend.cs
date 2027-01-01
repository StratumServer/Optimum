using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Cairo;
using OpenTK.Graphics.OpenGL;
using OpenTK.Windowing.GraphicsLibraryFramework;
using SkiaSharp;
using Vintagestory.API.Client;

namespace Vintagestory.Client.NoObf
{
	/// <summary>OpenGL and Skia implementation for the opt-in GUI renderer contract.</summary>
	public static class OptimumGuiGpuProbeBackend
	{
		private const int Width = OptimumGuiGpuProbe.ReadbackWidth;
		private const int Height = OptimumGuiGpuProbe.ReadbackHeight;
		internal const string ProbePendingDirectoryName = ".optimum";
		internal const string ProbePendingFileName = "skia-gpu-probe.pending";
		private const int MaxProbeBreadcrumbBytes = 2048;
		// Isolated Pharos test seam for exercising the real raster-upload recovery.
		internal static bool ForceSkiaCpuFallbackForTest;
		internal static bool ForceSkiaCpuPreflightFallbackForTest;
		// Raises a GL error after the Ganesh render sealed the display list, to cover the Skia CPU recovery.
		internal static bool ForceGlErrorAfterCandidateForTest;
		// Lets the GPU route run on a software renderer (the CI lane has only llvmpipe).
		internal static bool AllowSoftwareRendererForTest;
		private static int attempted;
		// GL_GUILTY/INNOCENT/UNKNOWN_CONTEXT_RESET. Zero means no simulated reset is pending.
		// A real driver reports a reset once, so the simulated status is consumed on first read.
		private static int simulatedContextResetStatusForTest;
		private static int simulatedContextResetSkipChecksForTest;
		private static long contextResetCount;
		private static string lastContextResetReason;
		// Once a reset is seen the context identity stays untrusted until the engine confirms a new context.
		private static bool contextResetLatched;
		private static IntPtr contextResetLatchedHandle;
		private static IntPtr resetSupportHandle;
		private static bool resetSupportValue;
		private static long renderFrameStamp;
		private static long lastCleanResetFrameStamp;
		private static IntPtr lastCleanResetContextHandle;
		private static IntPtr cachedContextHandle;
		private static int cachedContextThreadId;
		private static SkiaGlBindings cachedBindings;
		private static GRGlInterface cachedGlInterface;
		private static GRContext cachedContext;
		private static RecordedGpuBlur cachedBlur;
		private static int persistentScratchFramebuffer;
		private static int persistentIsolatedVertexArray;
		// Framebuffer and vertex array names belong to the context that generated them.
		private static IntPtr persistentObjectsContextHandle;
		private static readonly object contextLock = new object();
		private const int SmallSurfaceMaxPixels = 128 * 128;
		private static readonly SKSurfaceProperties rgbHorizontalProperties = new SKSurfaceProperties(SKPixelGeometry.RgbHorizontal);
		[ThreadStatic] private static byte[] smallUploadScratch;
		/// <summary>Number of device/context resets that made GUI rendering fail closed.</summary>
		public static long ContextResetCount => Interlocked.Read(ref contextResetCount);
		/// <summary>Reason string of the last observed reset, or null.</summary>
		public static string LastContextResetReason => Volatile.Read(ref lastContextResetReason);
		/// <summary>True while a reset is latched against the current context.</summary>
		public static bool ContextResetLatched => Volatile.Read(ref contextResetLatched);
		/// <summary>
		/// Makes a later reset-status read report the given GL status (0x8253 guilty, 0x8254 innocent, 0x8255 unknown).
		/// <paramref name="skipChecks"/> reset-status reads return no error first, so a test can place the reset after
		/// the pre-render checks. The status is consumed on delivery, as a driver reports a reset once.
		/// </summary>
		internal static void SimulateContextResetForTest(int glStatus = 0x8253, int skipChecks = 0)
		{
			Volatile.Write(ref simulatedContextResetSkipChecksForTest, Math.Max(0, skipChecks));
			Volatile.Write(ref simulatedContextResetStatusForTest, glStatus);
		}
		/// <summary>Advances the per-frame stamp so fast icon/label CPU uploads query GL reset status at most once per frame.</summary>
		public static void AdvanceRenderFrame()
		{
			Interlocked.Increment(ref renderFrameStamp);
		}
		/// <summary>Call after the OpenGL context was destroyed and recreated; clears the reset latch and per-context caches.</summary>
		public static void AcknowledgeContextRecreated()
		{
			Volatile.Write(ref contextResetLatched, false);
			contextResetLatchedHandle = IntPtr.Zero;
			resetSupportHandle = IntPtr.Zero;
			resetSupportValue = false;
			Interlocked.Exchange(ref renderFrameStamp, 0L);
			Interlocked.Exchange(ref lastCleanResetFrameStamp, 0L);
			Volatile.Write(ref lastCleanResetContextHandle, IntPtr.Zero);
			Volatile.Write(ref simulatedContextResetStatusForTest, 0);
			Volatile.Write(ref simulatedContextResetSkipChecksForTest, 0);
			InvalidateCachedContext();
		}

		private static void AbandonAndDisposeContext(ref GRContext context)
		{
			if (context != null)
			{
				try { context.AbandonContext(false); context.Dispose(); } catch { }
				context = null;
			}
		}

		/// <summary>Invalidates and disposes the cached Skia GRContext.</summary>
		public static void InvalidateCachedContext()
		{
			cachedDeviceIdentity = null;
			lock (contextLock)
			{
				if (cachedBlur != null)
				{
					try { cachedBlur.Dispose(); } catch { }
					cachedBlur = null;
				}
				AbandonAndDisposeContext(ref cachedContext);
				if (cachedGlInterface != null)
				{
					try { cachedGlInterface.Dispose(); } catch { }
					cachedGlInterface = null;
				}
				if (cachedBindings != null)
				{
					try { cachedBindings.Dispose(); } catch { }
					cachedBindings = null;
				}
				// A name generated by another context is not ours to delete here: in the current context it may
				// belong to a live object. Forget it; it dies with its own context.
				bool ownsPersistentObjects = persistentObjectsContextHandle != IntPtr.Zero && HasCurrentContext() &&
					CurrentContextHandle() == persistentObjectsContextHandle;
				if (persistentScratchFramebuffer != 0)
				{
					if (ownsPersistentObjects) { try { GL.DeleteFramebuffers(1, ref persistentScratchFramebuffer); } catch { } }
					persistentScratchFramebuffer = 0;
				}
				if (persistentIsolatedVertexArray != 0)
				{
					if (ownsPersistentObjects) { try { GL.DeleteVertexArrays(1, ref persistentIsolatedVertexArray); } catch { } }
					persistentIsolatedVertexArray = 0;
				}
				persistentObjectsContextHandle = IntPtr.Zero;
				cachedContextHandle = IntPtr.Zero;
				cachedContextThreadId = 0;
				GlStateSnapshot.InvalidateCapabilities();
			}
		}
		/// <summary>Reuse immutable CPU preparation without skipping legacy mod callbacks.</summary>
		public static bool RecordingPreparationReuseEnabled { get => RecordedPreparationCache.Enabled; set => RecordedPreparationCache.Enabled = value; }
		public static long RecordingPreparationCacheHits => RecordedPreparationCache.Hits;
		public static long RecordingPreparationCacheMisses => RecordedPreparationCache.Misses;
		public static long RecordingPreparationCacheEvictions => RecordedPreparationCache.Evictions;
		public static long RecordingPreparationPathHits => RecordedPreparationCache.PathHits;
		public static long RecordingPreparationStrokeHits => RecordedPreparationCache.StrokeHits;
		public static long RecordingPreparationSvgHits => RecordedPreparationCache.PictureHits;
		public static long RecordingPreparationSvgRasterHits => RecordedPreparationCache.RasterHits;
		public static long RecordingPreparationCacheEntries => RecordedPreparationCache.Count;
		public static long RecordingPreparationCacheEstimatedBytes => RecordedPreparationCache.Bytes;
		/// <summary>Reset between measurements with no preparation in flight; retains cached resources.</summary>
		public static void ResetRecordingPreparationCounters() => RecordedPreparationCache.ResetCounters();
		public static void ClearRecordingPreparationCache() => RecordedPreparationCache.Clear();

		/// <summary>Opt-in CPU preparation elapsed timings, independent of cache reuse and GPU rendering.</summary>
		public static bool RecordingProfilingEnabled { get => SurfaceRecordingDiagnostics.ProfilingEnabled; set => SurfaceRecordingDiagnostics.ProfilingEnabled = value; }
		public static long RecordingProfileTimestampFrequency => System.Diagnostics.Stopwatch.Frequency;
		public static long RecordingDrawingCaptureCount => SurfaceRecordingDiagnostics.DrawingCaptures;
		public static long RecordingDrawingCaptureTicks => SurfaceRecordingDiagnostics.DrawingCaptureTicks;
		public static long RecordingPathCopyCount => SurfaceRecordingDiagnostics.PathCopies;
		public static long RecordingPathCopyTicks => SurfaceRecordingDiagnostics.PathCopyTicks;
		public static long RecordingPathConversionCount => SurfaceRecordingDiagnostics.PathConversions;
		public static long RecordingPathConversionTicks => SurfaceRecordingDiagnostics.PathConversionTicks;
		public static long RecordingStrokeOutlineCount => SurfaceRecordingDiagnostics.StrokeOutlines;
		public static long RecordingStrokeOutlineTicks => SurfaceRecordingDiagnostics.StrokeOutlineTicks;
		public static IReadOnlyDictionary<string, long> GetRecordingStageDiagnostics() => SurfaceRecordingDiagnostics.StageDiagnostics;
		/// <summary>Reset between measurements with no profiled operation in flight; preserves enabled state.</summary>
		public static void ResetRecordingProfiling() => SurfaceRecordingDiagnostics.ResetProfiling();

		public static long MaterializationAttemptCount => Vintagestory.API.Config.OptimumGuiMetrics.MaterializationAttemptCount;
		public static long MaterializationSuccessCount => Vintagestory.API.Config.OptimumGuiMetrics.MaterializationSuccessCount;
		public static long MaterializationFailureCount => Vintagestory.API.Config.OptimumGuiMetrics.MaterializationFailureCount;

		// One entry per actual first replay attempt, grouped by the trigger captured at the boundary.
		public static Dictionary<string, long> GetMaterializationDiagnostics ()
		{
			return Vintagestory.API.Config.OptimumGuiMetrics.GetMaterializationDiagnostics ();
		}

		public static Dictionary<string, long> GetCandidateFallbackDiagnostics ()
		{
			return Vintagestory.API.Config.OptimumGuiMetrics.GetGpuCandidateFallbackDiagnostics ();
		}

		public static void ResetRenderingDiagnostics ()
		{
			Vintagestory.API.Config.OptimumGuiMetrics.ResetMaterializationDiagnostics ();
		}

		internal static void ResetProbeAttempt()
		{
			if (!OptimumGuiGpuProbe.GuiRenderingEnabled)
			{
				Interlocked.Exchange(ref attempted, 0);
			}
		}

		public static string TryRunOnce(int expectedContextThreadId)
				{
					if (Volatile.Read(ref attempted) != 0)
						return null;
					if (!OptimumGuiGpuProbe.Enabled && !Vintagestory.API.Config.OptimumConfig.GuiGpuRenderRequested)
						return null;
					if (Environment.CurrentManagedThreadId != expectedContextThreadId)
						return "Optimum Skia GL probe skipped: caller is not on the context-owning thread.";
					if (!HasCurrentContext())
						return "Optimum Skia GL probe skipped: no current GLFW OpenGL context.";
					if (ContextWasReset(out string probeResetReason))
						return "Optimum Skia GL probe skipped: " + probeResetReason + "; GUI rendering stays on the recorded display list until a new context is confirmed.";
					if (Interlocked.CompareExchange(ref attempted, 1, 0) != 0)
						return null;
					if (!MatchesCertifiedDevice())
					{
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						bool downgraded = Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return downgraded
							? "Optimum Skia GL probe skipped: current OpenGL context is not eligible for GPU GUI rendering; downgraded GUI backend to skia-cpu."
							: "Optimum Skia GL probe skipped: current OpenGL context is not eligible for GPU GUI rendering.";
					}
					string preexistingErrors = DrainPreexistingGlErrors();
					if (preexistingErrors != null)
					{
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return "Optimum Skia GL probe skipped before mutation; preexisting GL errors were consumed: " + preexistingErrors;
					}

					string renderer = SafeGetString(StringName.Renderer);
					string version = SafeGetString(StringName.Version);
					if (!IsOpenGl3OrNewer(version))
					{
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return "Optimum Skia GL probe skipped; renderer=" + renderer + "; GL=" + version + "; reason=OpenGL 3.0 or newer is required for state capture.";
					}
					if (!AllowSoftwareRendererForTest && OptimumGuiGpuProbe.IsSoftwareRenderer(renderer))
					{
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return "Optimum Skia GL probe skipped; renderer=" + renderer + "; GL=" + version + "; reason=software OpenGL renderers are not enabled for GPU GUI rendering.";
					}

					string dataPath = Vintagestory.API.Config.GamePaths.DataPath;
					if (ConsumePreviousProbeCrashBreadcrumb(dataPath, renderer, version))
					{
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						bool downgraded = Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return downgraded
							? "Optimum Skia GL probe skipped: previous launch ended during Skia GL probe; renderer=" + renderer + "; GL=" + version + "; downgraded GUI backend to skia-cpu."
							: "Optimum Skia GL probe skipped: previous launch ended during Skia GL probe; renderer=" + renderer + "; GL=" + version + ".";
					}

					bool wroteBreadcrumb = TryWriteProbeBreadcrumb(dataPath, renderer, version);
					try
					{
						string readbackFailure;
						if (!RunProbe(out readbackFailure))
						{
							Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
							Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
							return "Optimum Skia GL probe failed; renderer=" + renderer + "; GL=" + version + "; reason=" + readbackFailure;
						}
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(true);
						return "Optimum Skia GL probe passed; renderer=" + renderer + "; GL=" + version + "; target=8x8 RGBA8; readback=orientation, RGBA channels, premultiplied alpha";
					}
					catch (Exception exception)
					{
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return "Optimum Skia GL probe failed; renderer=" + renderer + "; GL=" + version + "; reason=" + exception.GetType().Name + ": " + exception.Message;
					}
					finally
					{
						if (wroteBreadcrumb)
						{
							ClearProbeBreadcrumb(dataPath);
						}
					}
				}

		internal static string BuildProbeBreadcrumbFingerprint(string renderer, string version) =>
			(renderer ?? string.Empty).Trim() + "\n" + (version ?? string.Empty).Trim();

		private static bool TryResolveSafeProbeBreadcrumbPath(string dataPath, bool requireDataPathExists, out string dir, out string path)
		{
			dir = null;
			path = null;
			if (string.IsNullOrWhiteSpace(dataPath))
				return false;

			try
			{
				if (requireDataPathExists && !Directory.Exists(dataPath))
					return false;

				dir = System.IO.Path.Combine(dataPath, ProbePendingDirectoryName);
				path = System.IO.Path.Combine(dir, ProbePendingFileName);
				if (IsReparsePoint(dir) || IsReparsePoint(path))
					return false;

				return true;
			}
			catch (ArgumentException) { return false; }
			catch (NotSupportedException) { return false; }
			catch (System.Security.SecurityException) { return false; }
			catch (IOException) { return false; }
			catch (UnauthorizedAccessException) { return false; }
		}

		internal static bool ConsumePreviousProbeCrashBreadcrumb(string dataPath, string renderer, string version)
		{
			if (!TryResolveSafeProbeBreadcrumbPath(dataPath, requireDataPathExists: true, out _, out string path))
				return false;

			try
			{
				if (!File.Exists(path))
					return false;
			}
			catch (ArgumentException) { return false; }
			catch (NotSupportedException) { return false; }
			catch (System.Security.SecurityException) { return false; }
			catch (IOException) { return false; }
			catch (UnauthorizedAccessException) { return false; }

			string saved = null;
			try
			{
				using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
				{
					byte[] buffer = new byte[MaxProbeBreadcrumbBytes + 1];
					int offset = 0;
					while (offset < buffer.Length)
					{
						int read = stream.Read(buffer, offset, buffer.Length - offset);
						if (read == 0) break;
						offset += read;
					}
					if (offset > 0 && offset <= MaxProbeBreadcrumbBytes)
					{
						saved = Encoding.UTF8.GetString(buffer, 0, offset);
					}
				}
			}
			catch (IOException) { return false; }
			catch (UnauthorizedAccessException) { return false; }
			catch (ArgumentException) { return false; }
			catch (NotSupportedException) { return false; }
			catch (System.Security.SecurityException) { return false; }
			finally
			{
				ClearProbeBreadcrumb(dataPath);
			}

			return saved != null
				&& string.Equals(saved, BuildProbeBreadcrumbFingerprint(renderer, version), StringComparison.Ordinal);
		}

		internal static bool TryWriteProbeBreadcrumb(string dataPath, string renderer, string version)
		{
			if (!TryResolveSafeProbeBreadcrumbPath(dataPath, requireDataPathExists: true, out string dir, out string path))
				return false;

			bool created = false;
			try
			{
				Directory.CreateDirectory(dir);
				if (IsReparsePoint(dir) || IsReparsePoint(path))
					return false;

				byte[] payload = Encoding.UTF8.GetBytes(BuildProbeBreadcrumbFingerprint(renderer, version));
				using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
				{
					created = true;
					stream.Write(payload, 0, payload.Length);
					stream.Flush(flushToDisk: true);
				}
				return true;
			}
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
			catch (ArgumentException) { }
			catch (NotSupportedException) { }
			catch (System.Security.SecurityException) { }

			if (created)
			{
				ClearProbeBreadcrumb(dataPath);
			}
			return false;
		}

		internal static void ClearProbeBreadcrumb(string dataPath)
		{
			if (!TryResolveSafeProbeBreadcrumbPath(dataPath, requireDataPathExists: false, out _, out string path))
				return;

			try
			{
				if (File.Exists(path))
					File.Delete(path);
			}
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
			catch (ArgumentException) { }
			catch (NotSupportedException) { }
			catch (System.Security.SecurityException) { }
		}

		private static bool IsReparsePoint(string path)
		{
			if (string.IsNullOrEmpty(path))
				return false;

			try
			{
				string trimmed = System.IO.Path.TrimEndingDirectorySeparator(path);
				if (trimmed.Length == 0)
					trimmed = path;

				return File.GetAttributes(trimmed).HasFlag(FileAttributes.ReparsePoint);
			}
			catch (FileNotFoundException) { return false; }
			catch (DirectoryNotFoundException) { return false; }
			catch (IOException) { return true; }
			catch (UnauthorizedAccessException) { return true; }
			catch (ArgumentException) { return true; }
			catch (NotSupportedException) { return true; }
			catch (System.Security.SecurityException) { return true; }
		}

		public static bool TryCreateCandidateTexture(Cairo.ImageSurface surface, bool linearMag, int expectedContextThreadId, out int candidateTexture, out string failureReason, int reusableTexture = 0)
				{
					const string DisplayListUnavailable = "candidate-display-list-unavailable";
					candidateTexture = 0;
					failureReason = null;
					if (!OptimumGuiGpuProbe.RenderingRequested)
					{
						failureReason = "rendering-not-requested";
						return false;
					}
					if (surface == null)
					{
						failureReason = "missing-surface";
						return false;
					}
					if (Environment.CurrentManagedThreadId != expectedContextThreadId)
					{
						failureReason = "missing-context-thread";
						return false;
					}
					if (surface.RecordingState != Cairo.SurfaceRecordingState.Recording)
					{
						string firstTrigger = surface.FirstMaterializationTrigger;
						if (surface.RecordingState == Cairo.SurfaceRecordingState.NativeMaterialized && firstTrigger != null)
						{
							failureReason = "surface-not-recording:NativeMaterialized:first-trigger=" + firstTrigger;
						}
						else failureReason = "surface-not-recording:" + surface.RecordingState;
						return false;
					}
					// A managed recording surface that a worker thread already rasterized and
					// flushed (such as the profiler canvas or a mod's background HUD) has its
					// pixels ready in memory for direct TexSubImage2D upload without touching
					// Ganesh, Skia CPU re-rasterization, or synchronous GL reset queries.
					if (surface.IsFlushedCrossThreadSurface)
					{
						failureReason = "flushed-cross-thread-surface";
						return false;
					}
					if (!HasCurrentContext())
					{
						failureReason = "missing-current-context";
						return false;
					}
					// A lost or reset context invalidates every GL name and the certification; do not touch GL
					// and leave the surface in Recording so the display list can be replayed on a new context.
					if (ContextWasReset(out string resetReason))
					{
						failureReason = resetReason;
						return false;
					}
					if (Vintagestory.API.Config.OptimumConfig.GuiSkiaCpuRequested)
					{
						return TryCreateCpuCandidateTexture(surface, expectedContextThreadId, linearMag,
							"skia-cpu-configured", out candidateTexture, out failureReason);
					}
					// A zero-area surface cannot be a complete framebuffer attachment (the vanilla scrollbar builds a
					// 20x0 handle texture). That is a property of the surface, not of the GPU backend: publish it
					// through the CPU route without downgrading the configured backend for the whole install.
					if (surface.Width <= 0 || surface.Height <= 0)
					{
						return TryCreateCpuCandidateTexture(surface, expectedContextThreadId, linearMag,
							"empty-surface", out candidateTexture, out failureReason);
					}
					if (ForceSkiaCpuPreflightFallbackForTest)
					{
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return TryCreateCpuCandidateTexture(surface, expectedContextThreadId, linearMag,
							"test-forced-gpu-preflight-failure", out candidateTexture, out failureReason);
					}
					if (!MatchesCertifiedDevice())
					{
						Interlocked.Exchange(ref attempted, 1);
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return TryCreateCpuCandidateTexture(surface, expectedContextThreadId, linearMag,
							"current-device-or-context-mismatch", out candidateTexture, out failureReason);
					}
					if (!IsOpenGl3OrNewer(cachedDeviceIdentity?.Version ?? SafeGetString(StringName.Version)))
					{
						Interlocked.Exchange(ref attempted, 1);
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return TryCreateCpuCandidateTexture(surface, expectedContextThreadId, linearMag,
							"OpenGL 3.0 or newer is required for state capture", out candidateTexture, out failureReason);
					}
					// Once the one-shot probe ran, TryRunOnce only repeats the checks above (one more reset-status
					// read, a driver round trip) and returns null; skip it.
					if (Volatile.Read(ref attempted) == 0) TryRunOnce(expectedContextThreadId);
					if (!OptimumGuiGpuProbe.GuiRenderingEnabled)
					{
						ScreenManager.Platform?.Logger?.Warning("[Optimum] GUI GPU rendering not eligible. Downgrading to Skia CPU.");
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						return TryCreateCpuCandidateTexture(surface, expectedContextThreadId, linearMag,
							"gpu-probe-not-passed", out candidateTexture, out failureReason);
					}
					// Drain pre-existing engine errors before capturing state so post-render
					// error checks only catch errors produced by the candidate render itself.
					DrainPreexistingGlErrors();

					IntPtr gpuContextHandle = CurrentContextHandle();
					if (persistentObjectsContextHandle != gpuContextHandle)
					{
						// New context: the scratch framebuffer and isolated vertex array names, and the capabilities
						// cached for the snapshot, belong to the previous one. Forget them without deleting.
						persistentScratchFramebuffer = 0;
						persistentIsolatedVertexArray = 0;
						persistentObjectsContextHandle = gpuContextHandle;
						GlStateSnapshot.InvalidateCapabilities();
					}

					GlStateSnapshot state = null;
					int texture = 0, framebuffer = 0, isolatedVertexArray = 0;
					bool rendered = false;
					// A reset seen while releasing Ganesh latches the context; keep its reason for the post-render check.
					string renderResetReason = null;
					try
					{
						state = GlStateSnapshot.Capture();
						if (persistentIsolatedVertexArray == 0)
						{
							persistentIsolatedVertexArray = state.CreateIsolatedVertexArray();
						}
						else
						{
							GL.BindVertexArray(persistentIsolatedVertexArray);
						}
						GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
						GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
						GL.ActiveTexture(TextureUnit.Texture0);
						if (reusableTexture != 0)
						{
							texture = reusableTexture;
						}
						else
						{
							GL.GenTextures(1, out texture);
						}
						GL.BindTexture(TextureTarget.Texture2D, texture);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, linearMag ? (int)TextureMagFilter.Linear : (int)TextureMagFilter.Nearest);
						if (reusableTexture == 0)
						{
							GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, surface.Width, surface.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
						}
						bool createdScratchFramebuffer = false;
						if (persistentScratchFramebuffer == 0)
						{
							GL.GenFramebuffers(1, out persistentScratchFramebuffer);
							createdScratchFramebuffer = true;
						}
						framebuffer = persistentScratchFramebuffer;
						GL.BindFramebuffer(FramebufferTarget.Framebuffer, framebuffer);
						GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, texture, 0);
						GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
						GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
						if ((createdScratchFramebuffer || reusableTexture != 0 || ScreenManager.Platform?.GlErrorChecking == true) &&
							GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != FramebufferErrorCode.FramebufferComplete)
							throw new InvalidOperationException("Candidate GUI framebuffer is incomplete.");
						if (ForceSkiaCpuFallbackForTest)
							throw new InvalidOperationException("Forced Ganesh failure for Skia CPU fallback coverage.");

						GL.Viewport(0, 0, surface.Width, surface.Height);
						GL.Disable(EnableCap.ScissorTest);
						GL.Disable(EnableCap.Blend);
						GL.Disable(EnableCap.DepthTest);
						GL.Disable(EnableCap.StencilTest);
						GL.Disable(EnableCap.CullFace);
						GL.Disable((EnableCap)0x8DB9);
						if (state.SupportsRasterizerDiscard) GL.Disable((EnableCap)0x8C89); // RASTERIZER_DISCARD
						GL.ColorMask(true, true, true, true);
						GL.DepthMask(true);
						GL.StencilMask(0xFFFFFFFF);
						GL.PixelStore(PixelStoreParameter.PackAlignment, 1);
						GL.PixelStore((PixelStoreParameter)0x0D02, 0); // PACK_ROW_LENGTH
						GL.PixelStore((PixelStoreParameter)0x0D03, 0); // PACK_SKIP_ROWS
						GL.PixelStore((PixelStoreParameter)0x0D04, 0); // PACK_SKIP_PIXELS
						GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
						GL.PixelStore((PixelStoreParameter)0x0CF2, 0); // UNPACK_ROW_LENGTH
						GL.PixelStore((PixelStoreParameter)0x0CF3, 0); // UNPACK_SKIP_ROWS
						GL.PixelStore((PixelStoreParameter)0x0CF4, 0); // UNPACK_SKIP_PIXELS

						IntPtr operationContext = CurrentContextHandle();
						GRContext context;
						RecordedGpuBlur blur;
						bool abandonOnExit = false;
						lock (contextLock)
						{
							// No reset-status read here: the pre-render check above ran with only our own state setup since,
							// and the post-render checks always run, so a reset in between still fails the upload closed.
							if (cachedContext == null || cachedContextHandle != operationContext || cachedContextThreadId != expectedContextThreadId)
							{
								if (cachedBlur != null)
								{
									try { cachedBlur.Dispose(); } catch { }
									cachedBlur = null;
								}
								AbandonAndDisposeContext(ref cachedContext);
								if (cachedGlInterface != null)
								{
									try { cachedGlInterface.Dispose(); } catch { }
									cachedGlInterface = null;
								}
								if (cachedBindings != null)
								{
									try { cachedBindings.Dispose(); } catch { }
									cachedBindings = null;
								}

								cachedBindings = new SkiaGlBindings(persistentIsolatedVertexArray);
								cachedGlInterface = GRGlInterface.Create(cachedBindings.GetProcedureAddress);
								if (cachedGlInterface == null) throw new InvalidOperationException("Skia could not create an OpenGL interface.");
								cachedContext = GRContext.CreateGl(cachedGlInterface);
								if (cachedContext == null) throw new InvalidOperationException("Skia could not create the current-context GPU backend.");
								cachedContext.SetResourceCacheLimit(64 * 1024 * 1024);
								cachedContextHandle = operationContext;
								cachedContextThreadId = expectedContextThreadId;
							}
							else
							{
								cachedBindings.SetIsolatedVertexArray(persistentIsolatedVertexArray);
							}
							cachedBlur ??= new RecordedGpuBlur(cachedContext);
							cachedBlur.ResetPerUploadState();
							context = cachedContext;
							blur = cachedBlur;
						}

						try
						{
							context.ResetContext(GRGlBackendState.All);
							var info = new GRGlFramebufferInfo((uint)framebuffer, (uint)PixelInternalFormat.Rgba8);
							using (var target = new GRBackendRenderTarget(surface.Width, surface.Height, 0, 0, info))
							using (SKSurface skSurface = SKSurface.Create(context, target, GRSurfaceOrigin.TopLeft, SKColorType.Rgba8888, rgbHorizontalProperties))
							{
								if (skSurface == null) throw new InvalidOperationException("Skia rejected the candidate GUI framebuffer.");
								if (!surface.TryDrawRecordedCommands(skSurface, blur))
								{
									failureReason = DisplayListUnavailable;
								}
								else
								{
									// One flush-and-submit covers this surface and any offscreen blur work. Each further
									// submit only repeated Ganesh's glGetError drain (a driver round trip). That drain
									// (GrGLGpu::onSubmitToGpu -> clearErrorsAndCheckForOOM, skipped only for WebGL and
									// Chrome's command buffer) also leaves no error for a glGetError here to see; GL errors
									// from this upload are still caught after the state restore below.
									context.Flush(submit: true, synchronous: false);
									context.ResetContext(GRGlBackendState.All);
									if (ForceGlErrorAfterCandidateForTest) GL.Disable((EnableCap)0);
									rendered = true;
								}
							}
						}
						catch
						{
							abandonOnExit = true;
							throw;
						}
						finally
						{
							bool releaseResources = operationContext != IntPtr.Zero && CurrentContextHandle() == operationContext;
							if (releaseResources && ContextWasReset(out renderResetReason)) { releaseResources = false; abandonOnExit = true; }
							if (abandonOnExit)
							{
								lock (contextLock)
								{
									if (ReferenceEquals(cachedBlur, blur)) cachedBlur = null;
									cachedContext = null;
									cachedContextHandle = IntPtr.Zero;
								}
								context.AbandonContext(releaseResources);
								try { blur?.Dispose(); } catch { }
							}
						}
					}
					catch (Exception exception)
					{
						rendered = false;
						failureReason = "candidate-render-exception:" + exception.GetType().Name + ":" + exception.Message;
					}
					finally
					{
						try
						{
							if (framebuffer != 0)
							{
								if (framebuffer == persistentScratchFramebuffer)
								{
									GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, 0, 0);
									GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
								}
								else
								{
									GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
									GL.DeleteFramebuffers(1, ref framebuffer);
									framebuffer = 0;
								}
							}
						}
						catch (Exception exception) { rendered = false; failureReason = "framebuffer-cleanup-exception:" + exception.GetType().Name + ":" + exception.Message; }
						// Cleanup changes the framebuffer binding; restore the caller's state last.
						if (state != null)
						{
							try { state.Restore(ref isolatedVertexArray); }
							catch (Exception exception) { rendered = false; failureReason = "gl-state-restore-exception:" + exception.GetType().Name + ":" + exception.Message; }
						}

						try
						{
							if (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError)
							{
								rendered = false;
								failureReason = "gl-error-after-candidate";
								while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { }
							}
						}
						catch (Exception exception) { rendered = false; failureReason = "gl-error-query-exception:" + exception.GetType().Name + ":" + exception.Message; }
					}

					// A reset during the render leaves undefined pixels: never commit them.
					if (renderResetReason != null || ContextWasReset(out renderResetReason))
					{
						rendered = false;
						failureReason = renderResetReason;
						// The render sealed the recorder; reopen it so the display list can replay on a recreated context.
						surface.AbortGpuRender();
					}

					// A failed Ganesh render can still publish this display list without
					// entering the legacy Cairo materialization path. Rasterize with Skia's
					// CPU backend, then upload those pixels into the candidate GL texture.
					if (!rendered && renderResetReason == null && failureReason != null && failureReason != DisplayListUnavailable)
					{
						ScreenManager.Platform?.Logger?.Warning("[Optimum] GUI GPU render candidate failed: {0}. Downgrading to Skia CPU.", failureReason);
						Vintagestory.API.Config.OptimumConfig.SetGuiGpuBackendProbePassed(false);
						Vintagestory.API.Config.OptimumConfig.OnGuiGpuBackendFailure();
						string gpuFailure = failureReason;
						try
						{
							// A failure after the render (a GL error, a restore failure) leaves the recorder sealed, and the CPU
							// route replays a recording one. This is a no-op when the render failed before sealing.
							surface.AbortGpuRender();
							string uploadPreexistingErrors = UploadCpuSkiaTexture(surface, texture, linearMag);
							rendered = true;
							failureReason = "skia-cpu-fallback:ganesh=" + gpuFailure +
								(uploadPreexistingErrors == null ? string.Empty : ";drained-gl-errors=" + uploadPreexistingErrors);
						}
						catch (Exception exception)
						{
							rendered = false;
							Vintagestory.API.Config.OptimumConfig.OnGuiSkiaCpuBackendFailure();
							failureReason = "gpu-render-and-skia-cpu-upload-failed:" + gpuFailure + ";" + exception.GetType().Name + ":" + exception.Message;
						}
					}

					if (rendered && surface.CommitGpuRenderedCommands())
					{
						candidateTexture = texture;
						return true;
					}
					if (renderResetReason == null && failureReason != DisplayListUnavailable)
					{
						Vintagestory.API.Config.OptimumConfig.OnGuiSkiaCpuBackendFailure();
					}
					if (failureReason == null) failureReason = rendered
						? "display-list-commit-failed:state=" + surface.RecordingState + ";trigger=" + (surface.FirstMaterializationTrigger ?? "none")
						: "candidate-render-failed";
					try { if (texture != 0 && texture != reusableTexture) GL.DeleteTextures(1, ref texture); } catch { }
					try { while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { } } catch { }
					return false;
				}

				private static bool TryCreateCpuCandidateTexture(Cairo.ImageSurface surface, int expectedContextThreadId, bool linearMag,
					string gpuFailure, out int candidateTexture, out string failureReason)
				{
					candidateTexture = 0;
					failureReason = gpuFailure;
					if (surface == null || surface.RecordingState != Cairo.SurfaceRecordingState.Recording ||
						Environment.CurrentManagedThreadId != expectedContextThreadId || !HasCurrentContext()) return false;

					int texture = 0;
					try
					{
						GL.GenTextures(1, out texture);
						string uploadPreexistingErrors = UploadCpuSkiaTexture(surface, texture, linearMag);
						if (ContextWasReset(out string cpuResetReason))
						{
							try { GL.DeleteTextures(1, ref texture); } catch { }
							failureReason = cpuResetReason;
							surface.AbortGpuRender();
							return false;
						}
						if (!surface.CommitGpuRenderedCommands())
							throw new InvalidOperationException("Skia CPU output could not commit the GUI display list.");
						candidateTexture = texture;
						failureReason = "skia-cpu-fallback:gpu-preflight=" + gpuFailure +
							(uploadPreexistingErrors == null ? string.Empty : ";drained-gl-errors=" + uploadPreexistingErrors);
						return true;
					}
					catch (Exception exception)
					{
						if (texture != 0) try { GL.DeleteTextures(1, ref texture); } catch { }
						Vintagestory.API.Config.OptimumConfig.OnGuiSkiaCpuBackendFailure();
						failureReason = "skia-cpu-fallback-failed:gpu-preflight=" + gpuFailure + ";" + exception.GetType().Name + ":" + exception.Message;
						return false;
					}
				}

				public static unsafe bool TryUploadRgbaTexture(byte[] rgbaPixels, int width, int height, bool linearMag,
					int expectedContextThreadId, out int candidateTexture, out string failureReason)
				{
					candidateTexture = 0;
					failureReason = null;
					if (rgbaPixels == null || width <= 0 || height <= 0 || rgbaPixels.Length < checked(width * height * 4))
					{
						failureReason = "invalid-rgba-buffer";
						return false;
					}
					if (Environment.CurrentManagedThreadId != expectedContextThreadId)
					{
						failureReason = "wrong-thread";
						return false;
					}
					if (!OptimumGuiGpuProbe.GuiRenderingEnabled)
					{
						failureReason = "gui-gpu-disabled";
						return false;
					}
					IntPtr handle = CurrentContextHandle();
					if (handle == IntPtr.Zero)
					{
						failureReason = "no-current-context";
						return false;
					}
					if (ContextWasResetFast(handle, out string resetReason))
					{
						failureReason = resetReason;
						return false;
					}

					int texture = 0;
					try
					{
						GL.GenTextures(1, out texture);
						fixed (byte* ptr = rgbaPixels)
						{
							UploadMinimal2DTexture(texture, width, height, linearMag, PixelFormat.Rgba, (IntPtr)ptr, isSubImage: false, verifyGlErrors: false);
						}
						candidateTexture = texture;
						return true;
					}
					catch (Exception exception)
					{
						if (texture != 0) try { GL.DeleteTextures(1, ref texture); } catch { }
						failureReason = "svg-rgba-upload-failed:" + exception.GetType().Name + ":" + exception.Message;
						return false;
					}
				}

				public static unsafe bool TryCreateFastSmallTexture(Cairo.ImageSurface surface, bool linearMag,
					int expectedContextThreadId, out int candidateTexture, int reusableTexture = 0)
				{
					candidateTexture = 0;
					if (ForceSkiaCpuFallbackForTest || ForceSkiaCpuPreflightFallbackForTest || ForceGlErrorAfterCandidateForTest ||
						Volatile.Read(ref simulatedContextResetStatusForTest) != 0)
						return false;
					if (surface == null || surface.RecordingState != Cairo.SurfaceRecordingState.Recording)
						return false;
					if (surface.IsFlushedCrossThreadSurface)
						return false;
					int width = surface.Width;
					int height = surface.Height;
					if (width <= 0 || height <= 0 || width > 2048 || height > 2048 || (long)width * height > SmallSurfaceMaxPixels)
						return false;
					if (Environment.CurrentManagedThreadId != expectedContextThreadId)
						return false;
					// Glyph-run ShowText, blur and image compositing replay through runtime effects on the CPU raster, which can
					// take tens of milliseconds for one HUD line; those surfaces keep the Ganesh route. Pure paths and TextPath
					// outlines have no glyph shader and rasterize directly on the fast CPU route.
					if (!surface.IsPlainVectorRecording())
						return false;
					if (!OptimumGuiGpuProbe.GuiRenderingEnabled)
						return false;
					IntPtr handle = CurrentContextHandle();
					if (handle == IntPtr.Zero || ContextWasResetFast(handle, out _))
						return false;

					int requiredBytes = width * height * 4;
					byte[] scratch = smallUploadScratch;
					if (scratch == null || scratch.Length < requiredBytes)
					{
						smallUploadScratch = scratch = new byte[Math.Max(requiredBytes, 4096)];
					}

					int texture = 0;
					try
					{
						var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
						fixed (byte* ptr = scratch)
						{
							using (var rasterSurface = SKSurface.Create(info, (IntPtr)ptr, width * 4, rgbHorizontalProperties))
							{
								if (rasterSurface == null)
									return false;
								if (!surface.TryDrawRecordedCommands(rasterSurface))
									return false;
								rasterSurface.Canvas.Flush();
							}

							if (reusableTexture != 0)
							{
								texture = reusableTexture;
							}
							else
							{
								GL.GenTextures(1, out texture);
							}

							UploadMinimal2DTexture(texture, width, height, linearMag, PixelFormat.Bgra, (IntPtr)ptr, isSubImage: reusableTexture != 0, verifyGlErrors: false);
						}

						if (!surface.CommitGpuRenderedCommands())
						{
							if (texture != 0 && texture != reusableTexture) try { GL.DeleteTextures(1, ref texture); } catch { }
							surface.AbortGpuRender();
							return false;
						}

						candidateTexture = texture;
						return true;
					}
					catch
					{
						if (texture != 0 && texture != reusableTexture) try { GL.DeleteTextures(1, ref texture); } catch { }
						// A replay can throw after the recorder sealed. Reopen it so the Ganesh route can still draw it;
						// AbortGpuRender does nothing when the recorder never sealed.
						surface.AbortGpuRender();
						return false;
					}
				}

				private static string UploadCpuSkiaTexture(Cairo.ImageSurface surface, int texture, bool linearMag)
				{
					int width = Math.Max(1, surface.Width);
					int height = Math.Max(1, surface.Height);
					using (var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul)))
					using (var rasterSurface = SKSurface.Create(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, rgbHorizontalProperties))
					{
						if (rasterSurface == null)
							throw new InvalidOperationException("Skia could not create an LCD-capable software GUI surface.");
						if (!surface.TryDrawRecordedCommands(rasterSurface))
							throw new InvalidOperationException("Skia CPU could not seal the GUI display list: " + (surface.FirstMaterializationTrigger ?? "unknown-seal-rejection"));
						rasterSurface.Canvas.Flush();
						return UploadMinimal2DTexture(texture, width, height, linearMag, PixelFormat.Bgra, bitmap.GetPixels(), isSubImage: false);
					}
				}

				/// <summary>Uploads tightly packed 8-bit pixels into <paramref name="texture"/> and returns GL errors that were queued before the upload.</summary>
				private static string UploadMinimal2DTexture(int texture, int width, int height, bool linearMag,
					PixelFormat format, IntPtr pixels, bool isSubImage, bool verifyGlErrors = true)
				{
					// A CPU upload binds one texture and uploads pixels. It runs no Ganesh work, so it only needs to
					// restore what it writes: the texture binding of the current unit, the unpack buffer and the unpack
					// parameters. Reading and restoring the full Ganesh snapshot cost about 50 synchronous glGet calls.
					GL.GetInteger(GetPName.TextureBinding2D, out int callerTexture);
					GL.GetInteger((GetPName)0x88EF, out int callerUnpackBuffer); // PIXEL_UNPACK_BUFFER_BINDING
					GL.GetInteger((GetPName)0x0CF5, out int callerUnpackAlignment); // UNPACK_ALIGNMENT
					GL.GetInteger((GetPName)0x0CF2, out int callerUnpackRowLength); // UNPACK_ROW_LENGTH
					GL.GetInteger((GetPName)0x0CF3, out int callerUnpackSkipRows); // UNPACK_SKIP_ROWS
					GL.GetInteger((GetPName)0x0CF4, out int callerUnpackSkipPixels); // UNPACK_SKIP_PIXELS
					// Error flags stay set until read, so the check after the upload catches a failure of any step.
					// The per-step checks only name the step, so they follow the OpenGL error checking setting.
					bool checkEachStep = ScreenManager.Platform?.GlErrorChecking == true;
					bool checkGlErrors = verifyGlErrors || checkEachStep;
					// The CPU upload is also the recovery route after Ganesh or a preflight
					// failure. Do not mistake GL errors already queued by that failed
					// attempt (or the engine's preceding draw) for a failure of TexImage2D.
					string preexistingErrors = null;
					if (checkGlErrors)
					{
						preexistingErrors = DrainPreexistingGlErrors();
					}
					try
					{
						if (callerUnpackBuffer != 0) GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
						// Rows are width * 4 bytes, so any alignment up to 4 reads them without padding.
						if (callerUnpackAlignment > 4) GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
						if (callerUnpackRowLength != 0) GL.PixelStore((PixelStoreParameter)0x0CF2, 0);
						if (callerUnpackSkipRows != 0) GL.PixelStore((PixelStoreParameter)0x0CF3, 0);
						if (callerUnpackSkipPixels != 0) GL.PixelStore((PixelStoreParameter)0x0CF4, 0);
						if (checkEachStep) CheckCpuUploadGlError("prepare-unpack-state");
						GL.BindTexture(TextureTarget.Texture2D, texture);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, linearMag ? (int)TextureMagFilter.Linear : (int)TextureMagFilter.Nearest);
						if (checkEachStep) CheckCpuUploadGlError("bind-texture-and-set-filters");
						if (isSubImage)
							GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, height, format, PixelType.UnsignedByte, pixels);
						else
							GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, width, height, 0, format, PixelType.UnsignedByte, pixels);
						// With the per step checks off, any step since the drain may have raised this error.
						if (checkGlErrors)
						{
							CheckCpuUploadGlError(checkEachStep ? "upload-pixels" : "upload (step not isolated; turn on OpenGL error checking to name it)");
						}
					}
					finally
					{
						GL.BindTexture(TextureTarget.Texture2D, callerTexture);
						if (callerUnpackBuffer != 0) GL.BindBuffer(BufferTarget.PixelUnpackBuffer, callerUnpackBuffer);
						if (callerUnpackAlignment > 4) GL.PixelStore(PixelStoreParameter.UnpackAlignment, callerUnpackAlignment);
						if (callerUnpackRowLength != 0) GL.PixelStore((PixelStoreParameter)0x0CF2, callerUnpackRowLength);
						if (callerUnpackSkipRows != 0) GL.PixelStore((PixelStoreParameter)0x0CF3, callerUnpackSkipRows);
						if (callerUnpackSkipPixels != 0) GL.PixelStore((PixelStoreParameter)0x0CF4, callerUnpackSkipPixels);
					}
					return preexistingErrors;
				}

				private static void CheckCpuUploadGlError(string operation)
				{
					OpenTK.Graphics.OpenGL.ErrorCode error = GL.GetError();
					if (error != OpenTK.Graphics.OpenGL.ErrorCode.NoError)
						throw new InvalidOperationException("OpenGL Skia CPU texture " + operation + " failed: " + error + ".");
				}

		private static string DrainPreexistingGlErrors()
				{
					string errors = null;
					for (int i = 0; i < 64; i++)
					{
						OpenTK.Graphics.OpenGL.ErrorCode error = GL.GetError();
						if (error == OpenTK.Graphics.OpenGL.ErrorCode.NoError)
							return errors;
						errors = errors == null ? error.ToString() : errors + ", " + error;
					}
					return (errors ?? "unknown") + ", queue did not clear after 64 queries";
				}

		private static unsafe bool HasCurrentContext() => GLFW.GetCurrentContext() != null;

		private static unsafe IntPtr CurrentContextHandle() => (IntPtr)GLFW.GetCurrentContext();

		/// <summary>
		/// Fast-path per-frame context reset check for direct CPU icon/label uploads: queries glGetGraphicsResetStatus
		/// at most once per rendered frame per GL context handle while keeping latched resets fail-closed immediately.
		/// </summary>
		private static bool ContextWasResetFast(IntPtr handle, out string reason)
		{
			long frame = Interlocked.Read(ref renderFrameStamp);
			if (frame > 0 &&
				handle != IntPtr.Zero &&
				!Volatile.Read(ref contextResetLatched) &&
				Interlocked.Read(ref lastCleanResetFrameStamp) == frame &&
				Volatile.Read(ref lastCleanResetContextHandle) == handle)
			{
				reason = null;
				return false;
			}
			if (ContextWasReset(handle, out reason))
			{
				return true;
			}
			// Re-read the frame stamp after ContextWasReset because a context handle change calls
			// AcknowledgeContextRecreated() and resets renderFrameStamp to 0.
			long currentFrame = Interlocked.Read(ref renderFrameStamp);
			if (currentFrame > 0 && handle != IntPtr.Zero)
			{
				Volatile.Write(ref lastCleanResetContextHandle, handle);
				Interlocked.Exchange(ref lastCleanResetFrameStamp, currentFrame);
			}
			return false;
		}

		/// <summary>
		/// Checks glGetGraphicsResetStatus (OpenGL 4.5 or ARB/KHR_robustness) and the reset latch. On a reset it revokes the
		/// GUI GPU certification and reports a "context-reset" reason; the caller must fail closed without GL or Cairo work.
		/// </summary>
		private static bool ContextWasReset(out string reason) => ContextWasReset(CurrentContextHandle(), out reason);

		private static bool ContextWasReset(IntPtr handle, out string reason)
		{
			reason = null;
			if (contextResetLatched)
			{
				if (handle == contextResetLatchedHandle)
				{
					reason = "context-reset:latched:" + (Volatile.Read(ref lastContextResetReason) ?? "unknown");
					return true;
				}
				// A different native context handle is a new context; the old status no longer applies.
				AcknowledgeContextRecreated();
			}
			int status = ReadGraphicsResetStatus(handle);
			if (status == 0) return false;
			string name = status == 0x8253 ? "guilty" : status == 0x8254 ? "innocent" : status == 0x8255 ? "unknown" : "status-0x" + status.ToString("X");
			reason = "context-reset:" + name;
			Volatile.Write(ref lastContextResetReason, name);
			Interlocked.Increment(ref contextResetCount);
			contextResetLatchedHandle = handle;
			Volatile.Write(ref contextResetLatched, true);
			Vintagestory.API.Config.OptimumConfig.RevokeGuiGpuCertification();
			return true;
		}

		private static int ReadGraphicsResetStatus(IntPtr handle)
		{
			if (Volatile.Read(ref simulatedContextResetStatusForTest) != 0)
			{
				if (simulatedContextResetSkipChecksForTest > 0)
				{
					simulatedContextResetSkipChecksForTest--;
					return 0;
				}
				return Interlocked.Exchange(ref simulatedContextResetStatusForTest, 0);
			}
			if (!SupportsGraphicsResetStatus(handle)) return 0;
			try { return (int)GL.GetGraphicsResetStatus(); }
			catch { return 0; }
		}

		private static bool SupportsGraphicsResetStatus(IntPtr handle)
		{
			if (resetSupportHandle == handle && handle != IntPtr.Zero) return resetSupportValue;
			bool supported = false;
			try
			{
				if (IsOpenGl3OrNewer(SafeGetString(StringName.Version)))
				{
					GL.GetInteger(GetPName.MajorVersion, out int major);
					GL.GetInteger(GetPName.MinorVersion, out int minor);
					supported = major > 4 || (major == 4 && minor >= 5);
					if (!supported)
					{
						GL.GetInteger(GetPName.NumExtensions, out int count);
						for (int i = 0; i < count && !supported; i++)
						{
							string extension = GL.GetString(StringNameIndexed.Extensions, i);
							supported = extension == "GL_ARB_robustness" || extension == "GL_KHR_robustness";
						}
					}
				}
			}
			catch { supported = false; }
			resetSupportHandle = handle;
			resetSupportValue = supported;
			return supported;
		}

		// GL identity of one native context. Vendor/renderer/version/profile never change for a given handle,
		// so the ~7 synchronous glGet* calls (and their string allocations) run once per context, not per upload.
		private sealed class DeviceIdentity
		{
			internal IntPtr Handle; internal bool Usable;
			internal string Vendor, Renderer, Version; internal int Major, Minor, ProfileMask, ContextFlags;
		}
		private static DeviceIdentity cachedDeviceIdentity;

		private static bool MatchesCertifiedDevice()
		{
			try
			{
				IntPtr handle = CurrentContextHandle();
				DeviceIdentity identity = cachedDeviceIdentity;
				if (identity == null || handle == IntPtr.Zero || identity.Handle != handle)
				{
					identity = new DeviceIdentity { Handle = handle };
					identity.Vendor = SafeGetString(StringName.Vendor);
					identity.Renderer = SafeGetString(StringName.Renderer);
					identity.Version = SafeGetString(StringName.Version);
					GL.GetInteger(GetPName.MajorVersion, out identity.Major);
					GL.GetInteger(GetPName.MinorVersion, out identity.Minor);
					GL.GetInteger(GetPName.ContextProfileMask, out identity.ProfileMask);
					GL.GetInteger(GetPName.ContextFlags, out identity.ContextFlags);
					identity.Usable = !string.IsNullOrWhiteSpace(identity.Vendor) && identity.Vendor != "unknown" &&
						!string.IsNullOrWhiteSpace(identity.Renderer) && identity.Renderer != "unknown" &&
						!string.IsNullOrWhiteSpace(identity.Version) && identity.Version != "unknown" &&
						(AllowSoftwareRendererForTest || !OptimumGuiGpuProbe.IsSoftwareRenderer(identity.Renderer));
					if (handle != IntPtr.Zero && identity.Usable) cachedDeviceIdentity = identity;
				}
				return identity.Usable && (
					Vintagestory.API.Config.OptimumConfig.GuiGpuCertificationWaived ||
					Vintagestory.API.Config.OptimumConfig.GuiGpuDeviceMatches(identity.Vendor, identity.Renderer, identity.Version,
						identity.Major, identity.Minor, identity.ProfileMask, identity.ContextFlags));
			}
			catch
			{
				return false;
			}
		}

		private sealed class SkiaGlBindings : IDisposable
		{
			[UnmanagedFunctionPointer(CallingConvention.Winapi)]
			private delegate void BindVertexArrayDelegate(uint array);
			[UnmanagedFunctionPointer(CallingConvention.Winapi)]
			private delegate void ActiveTextureDelegate(uint texture);
			[UnmanagedFunctionPointer(CallingConvention.Winapi)]
			private delegate void BindTextureDelegate(uint target, uint texture);
			[UnmanagedFunctionPointer(CallingConvention.Winapi)]
			private delegate void BindSamplerDelegate(uint unit, uint sampler);

			private uint isolatedVertexArray;
			private readonly BindVertexArrayDelegate nativeBindVertexArray;
			private readonly BindVertexArrayDelegate bindVertexArray;
			// Texture-unit binds go through GlStateSnapshot so it captures exactly the units Ganesh touches.
			private readonly ActiveTextureDelegate nativeActiveTexture, activeTexture;
			private readonly BindTextureDelegate nativeBindTexture, bindTexture;
			private readonly BindSamplerDelegate nativeBindSampler, bindSampler;

			internal SkiaGlBindings(int isolatedVertexArray)
			{
				this.isolatedVertexArray = (uint)isolatedVertexArray;
				nativeBindVertexArray = Marshal.GetDelegateForFunctionPointer<BindVertexArrayDelegate>(GetGlProcedureAddress("glBindVertexArray"));
				bindVertexArray = BindVertexArray;
				nativeActiveTexture = Marshal.GetDelegateForFunctionPointer<ActiveTextureDelegate>(GetGlProcedureAddress("glActiveTexture"));
				activeTexture = ActiveTexture;
				nativeBindTexture = Marshal.GetDelegateForFunctionPointer<BindTextureDelegate>(GetGlProcedureAddress("glBindTexture"));
				bindTexture = BindTexture;
				IntPtr samplerProcedure = GetGlProcedureAddress("glBindSampler");
				if (samplerProcedure != IntPtr.Zero)
				{
					nativeBindSampler = Marshal.GetDelegateForFunctionPointer<BindSamplerDelegate>(samplerProcedure);
					bindSampler = BindSampler;
				}
			}

			internal void SetIsolatedVertexArray(int isolatedVertexArray)
			{
				this.isolatedVertexArray = (uint)isolatedVertexArray;
			}

			internal IntPtr GetProcedureAddress(string name)
			{
				switch (name)
				{
					case "glBindVertexArray": return Marshal.GetFunctionPointerForDelegate(bindVertexArray);
					case "glActiveTexture": return Marshal.GetFunctionPointerForDelegate(activeTexture);
					case "glBindTexture": return Marshal.GetFunctionPointerForDelegate(bindTexture);
					case "glBindSampler": return bindSampler == null ? IntPtr.Zero : Marshal.GetFunctionPointerForDelegate(bindSampler);
					default: return GetGlProcedureAddress(name);
				}
			}

			private void ActiveTexture(uint texture)
			{
				nativeActiveTexture(texture);
				GlStateSnapshot.NoteActiveTexture(texture);
			}

			private void BindTexture(uint target, uint texture)
			{
				GlStateSnapshot.BeforeTextureBind(target);
				nativeBindTexture(target, texture);
			}

			private void BindSampler(uint unit, uint sampler)
			{
				GlStateSnapshot.BeforeSamplerBind(unit);
				nativeBindSampler(unit, sampler);
			}

			private void BindVertexArray(uint array)
			{
				// Ganesh binds VAO 0 when allocating index buffers, even in a core context.
				// Give this interface a private default VAO so it cannot replace a caller's
				// retained (possibly already deleted) element buffer. Nonzero Skia VAOs pass through.
				nativeBindVertexArray(array == 0 ? isolatedVertexArray : array);
			}

			// Native function pointers do not root delegates. This scope outlives both
			// GRContext and GRGlInterface, including their native resource disposal.
			public void Dispose()
			{
				GC.KeepAlive(bindVertexArray);
				GC.KeepAlive(activeTexture);
				GC.KeepAlive(bindTexture);
				GC.KeepAlive(bindSampler);
			}
		}

		private static IntPtr GetGlProcedureAddress(string name)
		{
			// GLFW returns platform EGL entry points too, even when its current context is GLX.
			// Skia treats eglQueryString as proof of an EGL context and can dereference the
			// wrong context's dispatch table, so expose only OpenGL procedures here.
			if (name == null || name.StartsWith("egl", StringComparison.Ordinal)) return IntPtr.Zero;
			return GLFW.GetProcAddress(name);
		}

		private static bool RunProbe(out string failure)
				{
					failure = null;
					GlStateSnapshot state = null;
					int texture = 0;
					int framebuffer = 0;
					int isolatedVertexArray = 0;
					byte[] pixels = new byte[Width * Height * 4];
					string probeFailure = null;
					try
					{
						state = GlStateSnapshot.Capture();
						isolatedVertexArray = state.CreateIsolatedVertexArray();
						GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
						GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
						GL.PixelStore(PixelStoreParameter.PackAlignment, 1);
						GL.PixelStore((PixelStoreParameter)0x0D02, 0); // PACK_ROW_LENGTH
						GL.PixelStore((PixelStoreParameter)0x0D03, 0); // PACK_SKIP_ROWS
						GL.PixelStore((PixelStoreParameter)0x0D04, 0); // PACK_SKIP_PIXELS
						GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
						GL.PixelStore((PixelStoreParameter)0x0CF2, 0); // UNPACK_ROW_LENGTH
						GL.PixelStore((PixelStoreParameter)0x0CF3, 0); // UNPACK_SKIP_ROWS
						GL.PixelStore((PixelStoreParameter)0x0CF4, 0); // UNPACK_SKIP_PIXELS
						GL.ActiveTexture(TextureUnit.Texture0);
						GL.GenTextures(1, out texture);
						GL.BindTexture(TextureTarget.Texture2D, texture);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
						GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
						GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, Width, Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);

						GL.GenFramebuffers(1, out framebuffer);
						GL.BindFramebuffer(FramebufferTarget.Framebuffer, framebuffer);
						GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, texture, 0);
						GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
						GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
						FramebufferErrorCode framebufferStatus = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
						if (framebufferStatus != FramebufferErrorCode.FramebufferComplete)
							throw new InvalidOperationException("Probe framebuffer is incomplete: " + framebufferStatus + ".");

						GL.Viewport(0, 0, Width, Height);
						GL.Disable(EnableCap.ScissorTest);
						GL.Disable(EnableCap.Blend);
						GL.Disable(EnableCap.DepthTest);
						GL.Disable(EnableCap.StencilTest);
						GL.Disable(EnableCap.CullFace);
						GL.Disable((EnableCap)0x8DB9); // FRAMEBUFFER_SRGB
						if (state.SupportsRasterizerDiscard) GL.Disable((EnableCap)0x8C89); // RASTERIZER_DISCARD
						GL.ColorMask(true, true, true, true);
						GL.DepthMask(true);
						GL.StencilMask(0xFFFFFFFF);
						GL.PixelStore(PixelStoreParameter.PackAlignment, 1);
						GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
						GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
						GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);

						using (var bindings = new SkiaGlBindings(isolatedVertexArray))
						using (GRGlInterface glInterface = GRGlInterface.Create(bindings.GetProcedureAddress))
						{
							if (glInterface == null)
								throw new InvalidOperationException("Skia could not assemble an OpenGL interface using GLFW.GetProcAddress.");
							using (GRContext context = GRContext.CreateGl(glInterface))
							{
								if (context == null)
									throw new InvalidOperationException("Skia could not create a GPU context for the current OpenGL context.");
								IntPtr operationContext = CurrentContextHandle();
								try
								{
									context.ResetContext(GRGlBackendState.All);
									var framebufferInfo = new GRGlFramebufferInfo((uint)framebuffer, (uint)PixelInternalFormat.Rgba8);
									using (var target = new GRBackendRenderTarget(Width, Height, 0, 0, framebufferInfo))
									using (SKSurface surface = SKSurface.Create(context, target, GRSurfaceOrigin.BottomLeft, SKColorType.Rgba8888))
									{
										if (surface == null)
											throw new InvalidOperationException("Skia rejected the 8x8 RGBA8 framebuffer.");
										DrawProbePattern(surface.Canvas);
										surface.Flush();
										context.Flush();
										context.Submit(true);
										context.ResetContext(GRGlBackendState.All);
										GL.Finish();
										GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, framebuffer);
										GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
										GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
										GL.PixelStore(PixelStoreParameter.PackAlignment, 1);
										GL.PixelStore((PixelStoreParameter)0x0D02, 0); // PACK_ROW_LENGTH
										GL.PixelStore((PixelStoreParameter)0x0D03, 0); // PACK_SKIP_ROWS
										GL.PixelStore((PixelStoreParameter)0x0D04, 0); // PACK_SKIP_PIXELS
										GL.ReadPixels(0, 0, Width, Height, PixelFormat.Rgba, PixelType.UnsignedByte, pixels);
									}
								}
								finally
								{
									// Dispose only abandons Ganesh; release its GL objects while the owning context is usable.
									context.AbandonContext(operationContext != IntPtr.Zero && CurrentContextHandle() == operationContext && !ContextWasReset(out _));
								}
							}
						}
					}
					catch (Exception exception)
					{
						probeFailure = exception.GetType().Name + ": " + exception.Message;
					}
					finally
					{
						try { if (framebuffer != 0) { GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0); GL.DeleteFramebuffers(1, ref framebuffer); framebuffer = 0; } }
						catch (Exception exception) { probeFailure = AppendFailure(probeFailure, "framebuffer cleanup: " + exception.Message); }
						try { if (texture != 0) GL.DeleteTextures(1, ref texture); }
						catch (Exception exception) { probeFailure = AppendFailure(probeFailure, "texture cleanup: " + exception.Message); }
						// Cleanup changes the framebuffer binding; restore the caller's state last.
						if (state != null)
						{
							try { state.Restore(ref isolatedVertexArray); }
							catch (Exception exception) { probeFailure = AppendFailure(probeFailure, "GL state restore: " + exception.Message); }
						}

						// This method is invoked only after the engine's GL error check succeeded.
						// Consume errors produced by this probe so they cannot surface on a later upload.
						try
						{
							var firstError = GL.GetError();
							if (firstError != OpenTK.Graphics.OpenGL.ErrorCode.NoError)
								probeFailure = AppendFailure(probeFailure, "OpenGL error: " + firstError);
							while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { }
						}
						catch (Exception exception) { probeFailure = AppendFailure(probeFailure, "GL error query: " + exception.Message); }
					}

					if (probeFailure != null)
					{
						failure = probeFailure;
						return false;
					}
					if (!OptimumGuiGpuProbe.ValidateReadback(pixels, out failure))
						return false;
					return true;
				}

		private static void DrawProbePattern(SKCanvas canvas)
				{
					canvas.Clear(SKColors.Transparent);
					using (var paint = new SKPaint { IsAntialias = false })
					{
						paint.Color = new SKColor(240, 20, 30, 255);
						canvas.DrawRect(new SKRect(0, 0, 4, 4), paint);
						paint.Color = new SKColor(20, 230, 40, 255);
						canvas.DrawRect(new SKRect(4, 0, 8, 4), paint);
						paint.Color = new SKColor(30, 40, 240, 255);
						canvas.DrawRect(new SKRect(0, 4, 4, 8), paint);
						paint.Color = new SKColor(240, 160, 80, 128);
						canvas.DrawRect(new SKRect(4, 4, 8, 8), paint);
					}
				}

				private static string SafeGetString(StringName name)
				{
					try { return GL.GetString(name) ?? "unknown"; }
					catch { return "unavailable"; }
				}

				private static bool IsOpenGl3OrNewer(string version)
				{
					if (string.IsNullOrEmpty(version)) return false;
					int length = 0;
					while (length < version.Length && version[length] >= '0' && version[length] <= '9') length++;
					return length > 0 && int.TryParse(version.Substring(0, length), out int major) && major >= 3;
				}

		private static string AppendFailure(string existing, string added) => existing == null ? added : existing + "; " + added;

				private sealed class GlStateSnapshot
				{
					private static int cachedTrackedTextureUnits = -1;
					// Texture units captured eagerly. Seeded with unit 0 (this backend binds the candidate there) and the
					// last fragment unit (Ganesh's scratch unit); every other unit is captured the first time Ganesh binds
					// a texture or sampler on it (see BeforeTextureBind) and then joins this set for later uploads.
					private static int[] eagerUnitIndices;
					private static int eagerUnitCount;
					// Snapshot whose window is open: Ganesh's texture/sampler binds report to it through SkiaGlBindings.
					private static GlStateSnapshot armed;
					private static int armedActiveUnit = -1;
					private static bool cachedSamplerObjectsSupported;
					private static bool cachedSupportsRasterizerDiscard;

					internal static void InvalidateCapabilities()
					{
						cachedTrackedTextureUnits = -1;
						eagerUnitIndices = null;
						eagerUnitCount = 0;
					}

					private static void EnsureStaticCapabilities()
					{
						if (cachedTrackedTextureUnits >= 0) return;
						GL.GetInteger((GetPName)0x8B4D, out int textureUnitCount);
						if (textureUnitCount < 1 || textureUnitCount > 1024) textureUnitCount = 16;
						// Units are no longer captured by count (80-192 on AMD/NVIDIA): only those this backend or Ganesh binds.
						cachedTrackedTextureUnits = Math.Min(textureUnitCount, 16);
						// Ganesh binds uploads on the LAST fragment unit (GrGLGpu::bindTextureToScratchUnit:
						// lastUnitIdx = numTextureUnits() - 1) and program samplers from unit 0 upwards.
						GL.GetInteger((GetPName)0x8872, out int fragmentUnits);
						if (fragmentUnits < 1 || fragmentUnits > 1024) fragmentUnits = textureUnitCount;
						int last = Math.Min(fragmentUnits, textureUnitCount) - 1;
						eagerUnitIndices = new int[8];
						eagerUnitIndices[0] = 0;
						eagerUnitCount = 1;
						if (last > 0) eagerUnitIndices[eagerUnitCount++] = last;
						GL.GetInteger((GetPName)0x821B, out int glMajor);
						GL.GetInteger((GetPName)0x821C, out int glMinor);
						cachedSupportsRasterizerDiscard = glMajor >= 3;
						cachedSamplerObjectsSupported = glMajor > 3 || (glMajor == 3 && glMinor >= 3);
					}

					[ThreadStatic]
					private static GlStateSnapshot pooledInstance;

					private int readFramebuffer;
					private int drawFramebuffer;
					private int renderbuffer;
					private int activeTexture;
					private int[] unitIndices = new int[32];
					private int[] textureBindings = new int[32];
					private int[] samplerBindings = new int[32];
					private int unitCount;
					private bool lateCaptureFailed;
					private bool samplerObjectsSupported;
					private int currentProgram;
					private int vertexArray;
					private int arrayBuffer;
					private int pixelPackBuffer;
					private int pixelUnpackBuffer;
					private int packAlignment;
					private int unpackAlignment;
					private int packRowLength;
					private int packSkipRows;
					private int packSkipPixels;
					private int unpackRowLength;
					private int unpackSkipRows;
					private int unpackSkipPixels;
					private readonly int[] viewport = new int[4];
					private readonly int[] scissorBox = new int[4];
					private readonly bool[] colorMask = new bool[4];
					private bool scissorEnabled;
					private bool blendEnabled;
					private bool depthEnabled;
					private bool stencilEnabled;
					private bool cullEnabled;
					private bool framebufferSrgbEnabled;
					private bool rasterizerDiscardEnabled;
					private bool supportsRasterizerDiscard;
					private bool depthWriteEnabled;
					private int frontStencilFunction;
					private int frontStencilReference;
					private int frontStencilValueMask;
					private int frontStencilWriteMask;
					private int frontStencilFail;
					private int frontStencilDepthFail;
					private int frontStencilDepthPass;
					private int backStencilFunction;
					private int backStencilReference;
					private int backStencilValueMask;
					private int backStencilWriteMask;
					private int backStencilFail;
					private int backStencilDepthFail;
					private int backStencilDepthPass;
					private int frontFaceDirection;
					private int blendSourceRgb;
					private int blendDestinationRgb;
					private int blendSourceAlpha;
					private int blendDestinationAlpha;
					private int blendEquationRgb;
					private int blendEquationAlpha;
					private readonly float[] clearColor = new float[4];
					// State that Ganesh's context reset (GrGLGpu::onResetContext) changes and the engine can depend on.
					private bool polygonOffsetFillEnabled;
					private bool ditherEnabled;
					private bool multisampleEnabled;
					private bool programPointSizeEnabled;
					private readonly int[] polygonMode = new int[2];
					private float lineWidth;

					private GlStateSnapshot()
					{
						EnsureStaticCapabilities();
					}

					internal static GlStateSnapshot Capture()
					{
						GlStateSnapshot snapshot = pooledInstance ??= new GlStateSnapshot();
						snapshot.CaptureState();
						return snapshot;
					}

					private void CaptureState()
					{
						EnsureStaticCapabilities();
						supportsRasterizerDiscard = cachedSupportsRasterizerDiscard;
						samplerObjectsSupported = cachedSamplerObjectsSupported;

						GL.GetInteger((GetPName)0x8CAA, out readFramebuffer);
						GL.GetInteger((GetPName)0x8CA6, out drawFramebuffer);
						GL.GetInteger((GetPName)0x8CA7, out renderbuffer);
						GL.GetInteger((GetPName)0x84E0, out activeTexture);

						int eagerUnits = eagerUnitCount;
						if (unitIndices.Length < eagerUnits + 4)
						{
							int newCap = Math.Max(unitIndices.Length * 2, eagerUnits + 4);
							Array.Resize(ref unitIndices, newCap);
							Array.Resize(ref textureBindings, newCap);
							if (samplerObjectsSupported) Array.Resize(ref samplerBindings, newCap);
						}
						unitCount = 0;
						lateCaptureFailed = false;
						try
						{
							for (int i = 0; i < eagerUnits; i++)
							{
								int unit = eagerUnitIndices[i];
								GL.ActiveTexture((TextureUnit)(0x84C0 + unit));
								CaptureCurrentUnit(unit);
							}
						}
						finally { GL.ActiveTexture((TextureUnit)activeTexture); }

						GL.GetInteger((GetPName)0x8B8D, out currentProgram);
						GL.GetInteger((GetPName)0x85B5, out vertexArray);
						GL.GetInteger((GetPName)0x8894, out arrayBuffer);
						GL.GetInteger((GetPName)0x88ED, out pixelPackBuffer);
						GL.GetInteger((GetPName)0x88EF, out pixelUnpackBuffer);
						GL.GetInteger((GetPName)0x0D05, out packAlignment);
						GL.GetInteger((GetPName)0x0CF5, out unpackAlignment);
						GL.GetInteger((GetPName)0x0D02, out packRowLength);
						GL.GetInteger((GetPName)0x0D03, out packSkipRows);
						GL.GetInteger((GetPName)0x0D04, out packSkipPixels);
						GL.GetInteger((GetPName)0x0CF2, out unpackRowLength);
						GL.GetInteger((GetPName)0x0CF3, out unpackSkipRows);
						GL.GetInteger((GetPName)0x0CF4, out unpackSkipPixels);
						GL.GetInteger(GetPName.Viewport, viewport);
						GL.GetInteger(GetPName.ScissorBox, scissorBox);
						GL.GetBoolean((GetPName)0x0C23, colorMask);
						GL.GetFloat((GetPName)0x0C22, clearColor);
						scissorEnabled = GL.IsEnabled(EnableCap.ScissorTest);
						blendEnabled = GL.IsEnabled(EnableCap.Blend);
						depthEnabled = GL.IsEnabled(EnableCap.DepthTest);
						stencilEnabled = GL.IsEnabled(EnableCap.StencilTest);
						cullEnabled = GL.IsEnabled(EnableCap.CullFace);
						framebufferSrgbEnabled = GL.IsEnabled((EnableCap)0x8DB9);
						rasterizerDiscardEnabled = supportsRasterizerDiscard && GL.IsEnabled((EnableCap)0x8C89);
						depthWriteEnabled = GL.GetBoolean((GetPName)0x0B72);
						GL.GetInteger((GetPName)0x0B46, out frontFaceDirection);
						GL.GetInteger((GetPName)0x0B92, out frontStencilFunction);
						GL.GetInteger((GetPName)0x0B97, out frontStencilReference);
						GL.GetInteger((GetPName)0x0B93, out frontStencilValueMask);
						GL.GetInteger((GetPName)0x0B98, out frontStencilWriteMask);
						GL.GetInteger((GetPName)0x0B94, out frontStencilFail);
						GL.GetInteger((GetPName)0x0B95, out frontStencilDepthFail);
						GL.GetInteger((GetPName)0x0B96, out frontStencilDepthPass);
						GL.GetInteger((GetPName)0x8800, out backStencilFunction);
						GL.GetInteger((GetPName)0x8CA3, out backStencilReference);
						GL.GetInteger((GetPName)0x8CA4, out backStencilValueMask);
						GL.GetInteger((GetPName)0x8CA5, out backStencilWriteMask);
						GL.GetInteger((GetPName)0x8801, out backStencilFail);
						GL.GetInteger((GetPName)0x8802, out backStencilDepthFail);
						GL.GetInteger((GetPName)0x8803, out backStencilDepthPass);
						GL.GetInteger((GetPName)0x80C9, out blendSourceRgb);
						GL.GetInteger((GetPName)0x80C8, out blendDestinationRgb);
						GL.GetInteger((GetPName)0x80CB, out blendSourceAlpha);
						GL.GetInteger((GetPName)0x80CA, out blendDestinationAlpha);
						GL.GetInteger((GetPName)0x8009, out blendEquationRgb);
						GL.GetInteger((GetPName)0x883D, out blendEquationAlpha);
						polygonOffsetFillEnabled = GL.IsEnabled((EnableCap)0x8037);
						ditherEnabled = GL.IsEnabled((EnableCap)0x0BD0);
						multisampleEnabled = GL.IsEnabled((EnableCap)0x809D);
						programPointSizeEnabled = GL.IsEnabled((EnableCap)0x8642);
						GL.GetInteger((GetPName)0x0B40, polygonMode);
						GL.GetFloat((GetPName)0x0B21, out lineWidth);
						if (armed == null)
						{
							armed = this;
							armedActiveUnit = -1;
						}
					}

					// Records the binding of `unit`, which must be the active texture unit.
					private void CaptureCurrentUnit(int unit)
					{
						if (unitCount == unitIndices.Length)
						{
							Array.Resize(ref unitIndices, unitCount * 2);
							Array.Resize(ref textureBindings, unitCount * 2);
							if (samplerObjectsSupported) Array.Resize(ref samplerBindings, unitCount * 2);
						}
						unitIndices[unitCount] = unit;
						GL.GetInteger((GetPName)0x8069, out textureBindings[unitCount]);
						if (samplerObjectsSupported) GL.GetInteger((GetPName)0x8919, out samplerBindings[unitCount]);
						unitCount++;
					}

					private bool HasUnit(int unit)
					{
						for (int i = 0; i < unitCount; i++) if (unitIndices[i] == unit) return true;
						return false;
					}

					// Called by SkiaGlBindings after Ganesh's glActiveTexture.
					internal static void NoteActiveTexture(uint texture)
					{
						if (armed != null) armedActiveUnit = (int)texture - 0x84C0;
					}

					// Called by SkiaGlBindings before Ganesh's glBindTexture: capture the unit's caller binding first.
					internal static void BeforeTextureBind(uint target)
					{
						GlStateSnapshot snapshot = armed;
						if (snapshot == null || target != 0x0DE1) return; // GL_TEXTURE_2D, the only target restored
						try
						{
							if (armedActiveUnit < 0)
							{
								GL.GetInteger((GetPName)0x84E0, out int active);
								armedActiveUnit = active - 0x84C0;
							}
							snapshot.CaptureLate(armedActiveUnit, true);
						}
						catch { snapshot.lateCaptureFailed = true; }
					}

					// Called by SkiaGlBindings before Ganesh's glBindSampler.
					internal static void BeforeSamplerBind(uint unit)
					{
						GlStateSnapshot snapshot = armed;
						if (snapshot == null) return;
						try { snapshot.CaptureLate((int)unit, (int)unit == armedActiveUnit); }
						catch { snapshot.lateCaptureFailed = true; }
					}

					private void CaptureLate(int unit, bool unitIsActive)
					{
						if (unit < 0 || HasUnit(unit)) return;
						if (unitIsActive) CaptureCurrentUnit(unit);
						else
						{
							GL.GetInteger((GetPName)0x84E0, out int active);
							GL.ActiveTexture((TextureUnit)(0x84C0 + unit));
							try { CaptureCurrentUnit(unit); }
							finally { GL.ActiveTexture((TextureUnit)active); }
						}
						if (eagerUnitIndices == null) return;
						for (int i = 0; i < eagerUnitCount; i++) if (eagerUnitIndices[i] == unit) return;
						if (eagerUnitCount == eagerUnitIndices.Length) Array.Resize(ref eagerUnitIndices, eagerUnitCount * 2);
						eagerUnitIndices[eagerUnitCount++] = unit;
					}

					internal bool SupportsRasterizerDiscard => supportsRasterizerDiscard;

					internal int CreateIsolatedVertexArray()
					{
						GL.GenVertexArrays(1, out int isolated);
						OpenTK.Graphics.OpenGL.ErrorCode error = GL.GetError();
						if (isolated == 0 || error != OpenTK.Graphics.OpenGL.ErrorCode.NoError)
						{
							if (isolated != 0) try { GL.DeleteVertexArrays(1, ref isolated); } catch { }
							throw new InvalidOperationException("Could not isolate vertex array state for Skia GUI rendering: " + error + ".");
						}
						try
						{
							GL.BindVertexArray(isolated);
							error = GL.GetError();
							if (error != OpenTK.Graphics.OpenGL.ErrorCode.NoError)
								throw new InvalidOperationException("Could not bind an isolated VAO for Skia GUI rendering: " + error + ".");
							return isolated;
						}
						catch
						{
							try { GL.DeleteVertexArrays(1, ref isolated); } catch { }
							throw;
						}
					}

					internal void Restore(ref int isolatedVertexArray)
					{
						if (armed == this)
						{
							armed = null;
							armedActiveUnit = -1;
						}
						try
						{
							RestoreCapturedState();
							if (lateCaptureFailed) throw new InvalidOperationException("A texture unit bound by Skia could not be captured for restore.");
						}
						finally
						{
							if (isolatedVertexArray != 0)
							{
								int isolated = isolatedVertexArray;
								isolatedVertexArray = 0;
								GL.DeleteVertexArrays(1, ref isolated);
							}
						}
					}

					private void RestoreCapturedState()
					{
						GL.BindFramebuffer((FramebufferTarget)0x8CA8, readFramebuffer);
						GL.BindFramebuffer((FramebufferTarget)0x8CA9, drawFramebuffer);
						GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, renderbuffer);
						GL.UseProgram(currentProgram);
						GL.BindVertexArray(vertexArray);
						GL.BindBuffer(BufferTarget.ArrayBuffer, arrayBuffer);
						// Binding the untouched caller VAO also restores its element buffer. Do not
						// rebind its buffer name: a deleted buffer may still be attached to that VAO.
						GL.BindBuffer(BufferTarget.PixelPackBuffer, pixelPackBuffer);
						GL.BindBuffer(BufferTarget.PixelUnpackBuffer, pixelUnpackBuffer);
						GL.PixelStore(PixelStoreParameter.PackAlignment, packAlignment);
						GL.PixelStore(PixelStoreParameter.UnpackAlignment, unpackAlignment);
						GL.PixelStore((PixelStoreParameter)0x0D02, packRowLength);
						GL.PixelStore((PixelStoreParameter)0x0D03, packSkipRows);
						GL.PixelStore((PixelStoreParameter)0x0D04, packSkipPixels);
						GL.PixelStore((PixelStoreParameter)0x0CF2, unpackRowLength);
						GL.PixelStore((PixelStoreParameter)0x0CF3, unpackSkipRows);
						GL.PixelStore((PixelStoreParameter)0x0CF4, unpackSkipPixels);
						for (int i = 0; i < unitCount; i++)
						{
							int unit = unitIndices[i];
							GL.ActiveTexture((TextureUnit)(0x84C0 + unit));
							GL.BindTexture(TextureTarget.Texture2D, textureBindings[i]);
							if (samplerObjectsSupported) GL.BindSampler(unit, samplerBindings[i]);
						}
						GL.ActiveTexture((TextureUnit)activeTexture);
						GL.Viewport(viewport[0], viewport[1], viewport[2], viewport[3]);
						GL.Scissor(scissorBox[0], scissorBox[1], scissorBox[2], scissorBox[3]);
						GL.ColorMask(colorMask[0], colorMask[1], colorMask[2], colorMask[3]);
						GL.ClearColor(clearColor[0], clearColor[1], clearColor[2], clearColor[3]);
						SetEnabled(EnableCap.ScissorTest, scissorEnabled);
						SetEnabled(EnableCap.Blend, blendEnabled);
						SetEnabled(EnableCap.DepthTest, depthEnabled);
						SetEnabled(EnableCap.StencilTest, stencilEnabled);
						SetEnabled(EnableCap.CullFace, cullEnabled);
						SetEnabled((EnableCap)0x8DB9, framebufferSrgbEnabled);
						if (supportsRasterizerDiscard) SetEnabled((EnableCap)0x8C89, rasterizerDiscardEnabled);
						GL.DepthMask(depthWriteEnabled);
						GL.StencilFuncSeparate(StencilFace.Front, (StencilFunction)frontStencilFunction, frontStencilReference, frontStencilValueMask);
						GL.StencilMaskSeparate(StencilFace.Front, frontStencilWriteMask);
						GL.StencilOpSeparate(StencilFace.Front, (StencilOp)frontStencilFail, (StencilOp)frontStencilDepthFail, (StencilOp)frontStencilDepthPass);
						GL.StencilFuncSeparate(StencilFace.Back, (StencilFunction)backStencilFunction, backStencilReference, backStencilValueMask);
						GL.StencilMaskSeparate(StencilFace.Back, backStencilWriteMask);
						GL.StencilOpSeparate(StencilFace.Back, (StencilOp)backStencilFail, (StencilOp)backStencilDepthFail, (StencilOp)backStencilDepthPass);
						GL.FrontFace((FrontFaceDirection)frontFaceDirection);
						GL.BlendFuncSeparate((BlendingFactorSrc)blendSourceRgb, (BlendingFactorDest)blendDestinationRgb,
							(BlendingFactorSrc)blendSourceAlpha, (BlendingFactorDest)blendDestinationAlpha);
						GL.BlendEquationSeparate((BlendEquationMode)blendEquationRgb, (BlendEquationMode)blendEquationAlpha);
						SetEnabled((EnableCap)0x8037, polygonOffsetFillEnabled);
						SetEnabled((EnableCap)0x0BD0, ditherEnabled);
						SetEnabled((EnableCap)0x809D, multisampleEnabled);
						SetEnabled((EnableCap)0x8642, programPointSizeEnabled);
						GL.PolygonMode(MaterialFace.FrontAndBack, (PolygonMode)polygonMode[0]);
						GL.LineWidth(lineWidth);
					}

					private static void SetEnabled(EnableCap cap, bool enabled)
					{
						if (enabled) GL.Enable(cap);
						else GL.Disable(cap);
					}
				}


	}
}
