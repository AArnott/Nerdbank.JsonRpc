// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#if !NET || NETFRAMEWORK
using System.Reflection;
using System.Reflection.Emit;
#endif

namespace Nerdbank.JsonRpc;

/// <summary>
/// Cancels a compiler-linked <see cref="CancellationTokenSource"/> so one blocking callback
/// cannot prevent the async iterator from observing cancellation.
/// </summary>
internal static class CompilerLinkedCancellation
{
#if !NET || NETFRAMEWORK
	private const int NotCanceledState = 1;
	private const int NotifyingState = 2;
	private const int NotifyingCompleteState = 3;

	private static CompareExchangeState? compareExchangeState;

	private delegate int CompareExchangeState(CancellationTokenSource source, int value, int comparand);

	private static bool UseConcurrentCallbacks =>
#if NETFRAMEWORK
		true;
#else
		typeof(CancellationTokenSource).Assembly.GetName().Name == "mscorlib";
#endif
#endif

	/// <summary>
	/// Cancels <paramref name="linked"/> and runs its callbacks.
	/// </summary>
	/// <param name="linked">The compiler-created linked source.</param>
	/// <remarks>
	/// <see cref="CancellationTokenSource.Cancel()"/> runs callbacks one at a time.
	/// On .NET Framework those callbacks are stored by registering thread, not in last-in first-out order.
	/// An iterator callback that waits for <see langword="finally"/> can therefore run before
	/// <see cref="Task.Delay(int, CancellationToken)"/> is resumed. Disposal waits for the in-flight move,
	/// and the move waits for that delay, so both stay stuck.
	/// Core runtimes invoke callbacks last-registered first, which resumes the delay before earlier callbacks.
	/// </remarks>
	internal static void Cancel(CancellationTokenSource linked)
	{
#if !NET || NETFRAMEWORK
		if (UseConcurrentCallbacks && TryCancelWithoutBlockingCallbacks(linked))
		{
			return;
		}
#endif

		linked.Cancel();
	}

#if !NET || NETFRAMEWORK
	/// <summary>
	/// Marks <paramref name="linked"/> canceled and runs its callbacks concurrently.
	/// </summary>
	/// <param name="linked">The source to cancel.</param>
	/// <returns><see langword="true"/> when this path canceled the source.</returns>
	private static bool TryCancelWithoutBlockingCallbacks(CancellationTokenSource linked)
	{
		FieldInfo? stateField = GetField(linked, "_state", "m_state");
		FieldInfo? listsField = GetField(linked, "_registeredCallbacksLists", "m_registeredCallbacksLists");
		FieldInfo? kernelField = GetField(linked, "_kernelEvent", "m_kernelEvent");
		CompareExchangeState? exchange = GetCompareExchange(stateField);
		if (stateField is null || listsField is null || kernelField is null || exchange is null)
		{
			return false;
		}

		if (linked.IsCancellationRequested)
		{
			return true;
		}

		// Force the wait handle into existence so disposal waiters observe the flag.
		_ = linked.Token.WaitHandle;

		// Share the runtime's cancellation claim. A plain write can race the parent token
		// and dispatch the same registration twice.
		if (exchange(linked, NotifyingState, NotCanceledState) != NotCanceledState)
		{
			return true;
		}

		// Claim the registrations before the flag is visible. Disposal waits on that flag
		// and can otherwise clear the list before these callbacks are copied.
		bool signaled = false;
		try
		{
			List<CallbackInvocation> callbacks = SnapshotCallbacks(listsField.GetValue(linked));
			listsField.SetValue(linked, null);
			Signal(kernelField, linked);
			signaled = true;

			if (callbacks.Count == 0)
			{
				return true;
			}

			CallbackBatch batch = new(callbacks.Count);
			foreach (CallbackInvocation callback in callbacks)
			{
				batch.Add(callback);
				StartCallbackThread(batch);
			}

			batch.Wait();
			batch.ThrowIfFailed();
			return true;
		}
		finally
		{
			if (!signaled)
			{
				Signal(kernelField, linked);
			}

			stateField.SetValue(linked, NotifyingCompleteState);
		}
	}

	/// <summary>Sets the cancellation wait handle so disposal can observe the flag.</summary>
	/// <param name="kernelField">The field that stores the wait handle.</param>
	/// <param name="linked">The source being canceled.</param>
	private static void Signal(FieldInfo kernelField, CancellationTokenSource linked)
	{
		if (kernelField.GetValue(linked) is ManualResetEvent kernel)
		{
			kernel.Set();
		}
	}

	/// <summary>
	/// Builds an atomic state transition for the runtime cancellation field.
	/// </summary>
	/// <param name="stateField">The cancellation state field, if reflection found it.</param>
	/// <returns>The transition, or <see langword="null"/> when the field cannot be updated atomically.</returns>
	private static CompareExchangeState? GetCompareExchange(FieldInfo? stateField)
	{
		if (stateField is null)
		{
			return null;
		}

		CompareExchangeState? existing = Volatile.Read(ref compareExchangeState);
		if (existing is not null)
		{
			return existing;
		}

		try
		{
			DynamicMethod method = new(
				"CompareExchangeCancellationState",
				typeof(int),
				new[] { typeof(CancellationTokenSource), typeof(int), typeof(int) },
				typeof(CancellationTokenSource).Module,
				skipVisibility: true);
			ILGenerator il = method.GetILGenerator();
			il.Emit(OpCodes.Ldarg_0);
			il.Emit(OpCodes.Ldflda, stateField);
			il.Emit(OpCodes.Ldarg_1);
			il.Emit(OpCodes.Ldarg_2);
			il.Emit(OpCodes.Call, typeof(Interlocked).GetMethod(nameof(Interlocked.CompareExchange), new[] { typeof(int).MakeByRefType(), typeof(int), typeof(int) })!);
			il.Emit(OpCodes.Ret);
			CompareExchangeState created = (CompareExchangeState)method.CreateDelegate(typeof(CompareExchangeState));
			return Interlocked.CompareExchange(ref compareExchangeState, created, null) ?? created;
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or MemberAccessException or NotSupportedException)
		{
			return null;
		}
	}

	/// <summary>
	/// Runs one claimed callback off the thread pool.
	/// </summary>
	/// <param name="batch">The callback batch to execute.</param>
	/// <remarks>
	/// A callback may block until the iterator resumes, and that resume needs a pool thread.
	/// </remarks>
	private static void StartCallbackThread(CallbackBatch batch)
	{
		try
		{
			Thread thread = new(static state => ((CallbackBatch)state!).RunOne())
			{
				IsBackground = true,
			};
			batch.Track(thread);
			thread.Start(batch);
		}
		catch (Exception ex) when (ex is NotSupportedException or OutOfMemoryException or ThreadStartException)
		{
			batch.RunOne();
		}
	}

	private static FieldInfo? GetField(CancellationTokenSource linked, string monoName, string frameworkName)
	{
		for (Type? type = linked.GetType(); type is not null; type = type.BaseType)
		{
			FieldInfo? field = type.GetField(monoName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
				?? type.GetField(frameworkName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			if (field is not null)
			{
				return field;
			}
		}

		return null;
	}

	private static List<CallbackInvocation> SnapshotCallbacks(object? lists)
	{
		List<CallbackInvocation> callbacks = new();
		if (lists is not Array array)
		{
			return callbacks;
		}

		foreach (object? list in array)
		{
			if (list is null)
			{
				continue;
			}

			object? fragment = list.GetType().GetMethod("get_Tail", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(list, null);
			while (fragment is not null)
			{
				Type fragmentType = fragment.GetType();
				int length = (int)fragmentType.GetMethod("get_Length", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(fragment, null)!;
				MethodInfo getter = fragmentType.GetMethod("get_Item", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
				for (int i = length - 1; i >= 0; i--)
				{
					object? info = getter.Invoke(fragment, new object[] { i });
					if (info is not null)
					{
						callbacks.Add(CallbackInvocation.From(info));
					}
				}

				fragment = fragmentType.GetMethod("get_Prev", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(fragment, null);
			}
		}

		return callbacks;
	}

	private readonly struct CallbackInvocation
	{
		private readonly Action<object?> callback;
		private readonly object? state;
		private readonly ExecutionContext? executionContext;
		private readonly SynchronizationContext? synchronizationContext;

		private CallbackInvocation(Action<object?> callback, object? state, ExecutionContext? executionContext, SynchronizationContext? synchronizationContext)
		{
			this.callback = callback;
			this.state = state;
			this.executionContext = executionContext;
			this.synchronizationContext = synchronizationContext;
		}

		internal static CallbackInvocation From(object info)
		{
			object callbackField = GetFieldValue(info, "Callback", "m_callback")!;
			object? state = GetFieldValue(info, "StateForCallback", "m_stateForCallback");
			Action<object?> callback = callbackField as Action<object?> ?? (_ => ((Action)callbackField)());
			ExecutionContext? executionContext = GetFieldValue(info, "TargetExecutionContext", "m_executionContext") as ExecutionContext;
			SynchronizationContext? synchronizationContext = GetFieldValue(info, "TargetSyncContext", "m_syncContext") as SynchronizationContext;
			return new CallbackInvocation(callback, state, executionContext, synchronizationContext);
		}

		internal void Invoke()
		{
			if (this.synchronizationContext is not null)
			{
#pragma warning disable VSTHRD001 // Matches CancellationTokenSource.Cancel, which uses Send for captured contexts.
				this.synchronizationContext.Send(static state => ((CallbackInvocation)state!).InvokeCore(), this);
#pragma warning restore VSTHRD001
				return;
			}

			this.InvokeCore();
		}

		private static object? GetFieldValue(object info, string monoName, string frameworkName)
		{
			Type type = info.GetType();
			FieldInfo? field = type.GetField(monoName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
				?? type.GetField(frameworkName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			return field?.GetValue(info);
		}

		private void InvokeCore()
		{
			if (this.executionContext is not null)
			{
				ExecutionContext.Run(
					this.executionContext,
					static state =>
					{
						CallbackInvocation invocation = (CallbackInvocation)state!;
						invocation.callback(invocation.state);
					},
					this);
				return;
			}

			this.callback(this.state);
		}
	}

	private sealed class CallbackBatch
	{
		private readonly ManualResetEvent finished;
		private readonly object gate = new();
		private readonly Queue<CallbackInvocation> pending = new();
		private readonly List<Thread> workers = new();
		private List<Exception>? exceptions;
		private int remaining;

		internal CallbackBatch(int remaining)
		{
			this.remaining = remaining;
			this.finished = new ManualResetEvent(remaining == 0);
		}

		/// <summary>Records a worker so the event can be disposed after that worker has left <see cref="RunOne"/>.</summary>
		/// <param name="worker">The thread that will run one callback.</param>
		internal void Track(Thread worker)
		{
			lock (this.gate)
			{
				this.workers.Add(worker);
			}
		}

		internal CallbackBatch Add(CallbackInvocation callback)
		{
			lock (this.gate)
			{
				this.pending.Enqueue(callback);
			}

			return this;
		}

		internal void RunOne()
		{
			CallbackInvocation callback;
			lock (this.gate)
			{
				callback = this.pending.Dequeue();
			}

			try
			{
				callback.Invoke();
			}
			catch (Exception ex)
			{
				lock (this.gate)
				{
					this.exceptions ??= new List<Exception>();
					this.exceptions.Add(ex);
				}
			}
			finally
			{
				if (Interlocked.Decrement(ref this.remaining) == 0)
				{
					this.finished.Set();
				}
			}
		}

		internal void Wait()
		{
			this.finished.WaitOne();
			try
			{
				Thread[] workers;
				lock (this.gate)
				{
					workers = this.workers.ToArray();
				}

				// Join after the event is signaled so Set has returned and no worker still touches the handle.
				foreach (Thread worker in workers)
				{
					if (worker == Thread.CurrentThread || (worker.ThreadState & ThreadState.Unstarted) != 0)
					{
						continue;
					}

					worker.Join();
				}
			}
			finally
			{
				this.finished.Dispose();
			}
		}

		internal void ThrowIfFailed()
		{
			if (this.exceptions is { Count: > 0 })
			{
				throw new AggregateException(this.exceptions);
			}
		}
	}
#endif
}
