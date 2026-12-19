// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SystemTask = System.Threading.Tasks.Task;

namespace Microsoft.Coyote.Runtime
{
    /// <summary>
    /// Provides methods for interacting with tasks using the runtime.
    /// </summary>
    public static class TaskServices
    {
        /// <summary>
        /// Returns the continuation of an awaiter, guarded against the end of the test iteration
        /// that registered it.
        /// </summary>
        /// <remarks>
        /// A continuation registered directly on an awaiter (rather than by an async method) runs
        /// through the BCL's <c>AwaitTaskContinuation</c>, which rethrows any exception of the
        /// continuation on the thread pool, crashing the process. That happens when the
        /// iteration ends while the continuation is paused at a scheduling point (the runtime
        /// interrupts it with a <see cref="ThreadInterruptedException"/>, ignored in the same way
        /// as in <see cref="ControlledSynchronizationContext.Post"/>), or when it runs after the
        /// iteration ended (the runtime state it relies on, such as the synchronized blocks of
        /// its locks, is gone). So a continuation does not start once its iteration has ended,
        /// and what it throws after that is ignored.
        /// </remarks>
        internal static Action GuardContinuation(CoyoteRuntime runtime, Action continuation)
        {
            if (runtime is null || continuation is null)
            {
                return continuation;
            }

            return () =>
            {
                if (runtime.ExecutionStatus != ExecutionStatus.Running)
                {
                    return;
                }

                try
                {
                    continuation();
                }
                catch (Exception ex) when (ex.GetBaseException() is ThreadInterruptedException ||
                    runtime.ExecutionStatus != ExecutionStatus.Running)
                {
                    // Ignore the thread interruption, and failures after the iteration ended.
                }
            };
        }

        /// <summary>
        /// Pauses the current operation until the specified task completes or the wait is canceled.
        /// </summary>
        internal static void WaitUntilTaskCompletes(CoyoteRuntime runtime, SystemTask task,
            CancellationToken cancellationToken = default) =>
            WaitUntilTaskCompletes(runtime, default, task, cancellationToken);

        /// <summary>
        /// Pauses the current operation until the specified task completes or the wait is canceled.
        /// </summary>
        internal static void WaitUntilTaskCompletes(CoyoteRuntime runtime, ControlledOperation current, SystemTask task,
            CancellationToken cancellationToken = default)
        {
            if (task != null && !task.IsCompleted && !cancellationToken.IsCancellationRequested && runtime != null)
            {
                bool isTaskUncontrolled = runtime.CheckIfAwaitedTaskIsUncontrolled(task);
                if (current != null || runtime.TryGetExecutingOperation(out current))
                {
                    if (runtime.SchedulingPolicy is SchedulingPolicy.Interleaving)
                    {
                        runtime.PauseOperationUntil(current, () => task.IsCompleted || cancellationToken.IsCancellationRequested,
                            !isTaskUncontrolled, $"task '{task.Id}' to complete" +
                            (cancellationToken.CanBeCanceled ? " or the wait to be canceled" : string.Empty));
                    }
                    else if (runtime.SchedulingPolicy is SchedulingPolicy.Fuzzing)
                    {
                        runtime.DelayOperation(current);
                    }
                }
            }
        }

        /// <summary>
        /// Pauses the current operation until all of the specified tasks complete.
        /// </summary>
        internal static void WaitUntilAllTasksComplete(CoyoteRuntime runtime, SystemTask[] tasks) =>
            WaitUntilAllTasksComplete(runtime, tasks, default);

        /// <summary>
        /// Pauses the current operation until all of the specified tasks complete or
        /// the specified cancellation token is canceled.
        /// </summary>
        /// <remarks>
        /// The caller is responsible for observing the cancellation after the operation resumes.
        /// </remarks>
        internal static void WaitUntilAllTasksComplete(CoyoteRuntime runtime, SystemTask[] tasks,
            CancellationToken cancellationToken)
        {
            bool isAnyTaskUncontrolled = IsAnyTaskUncontrolled(runtime, tasks);
            if (runtime.TryGetExecutingOperation(out ControlledOperation current))
            {
                if (runtime.SchedulingPolicy is SchedulingPolicy.Interleaving)
                {
                    string description = string.Format("all tasks ('{0}') to complete",
                        string.Join("', '", tasks.Select(t => t.Id.ToString())));
                    if (cancellationToken.CanBeCanceled)
                    {
                        runtime.PauseOperationUntil(current,
                            () => cancellationToken.IsCancellationRequested || tasks.All(t => t.IsCompleted),
                            !isAnyTaskUncontrolled, description + " or the wait to be canceled");
                    }
                    else
                    {
                        runtime.PauseOperationUntil(current, () => tasks.All(t => t.IsCompleted),
                            !isAnyTaskUncontrolled, description);
                    }
                }
                else if (runtime.SchedulingPolicy is SchedulingPolicy.Fuzzing)
                {
                    runtime.DelayOperation(current);
                }
            }
        }

        /// <summary>
        /// Pauses the current operation until any of the specified tasks completes.
        /// </summary>
        internal static void WaitUntilAnyTaskCompletes(CoyoteRuntime runtime, SystemTask[] tasks)
        {
            bool isAnyTaskUncontrolled = IsAnyTaskUncontrolled(runtime, tasks);
            if (runtime.TryGetExecutingOperation(out ControlledOperation current))
            {
                if (runtime.SchedulingPolicy is SchedulingPolicy.Interleaving)
                {
                    runtime.PauseOperationUntil(current, () => tasks.Any(t => t.IsCompleted), !isAnyTaskUncontrolled,
                        string.Format("any task ('{0}') to complete", string.Join("', '", tasks.Select(t => t.Id.ToString()))));
                }
                else if (runtime.SchedulingPolicy is SchedulingPolicy.Fuzzing)
                {
                    runtime.DelayOperation(current);
                }
            }
        }

        /// <summary>
        /// Checks if any of the specified tasks is uncontrolled.
        /// </summary>
        internal static bool IsAnyTaskUncontrolled(CoyoteRuntime runtime, IEnumerable<SystemTask> tasks)
        {
            bool isAnyTaskUncontrolled = false;
            foreach (var task in tasks)
            {
                if (!task.IsCompleted)
                {
                    isAnyTaskUncontrolled |= runtime.CheckIfAwaitedTaskIsUncontrolled(task);
                }
            }

            return isAnyTaskUncontrolled;
        }
    }
}
