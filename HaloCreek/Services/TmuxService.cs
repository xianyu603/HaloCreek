using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using HaloCreek.Infrastructure;
using HaloCreek.Logging;

namespace HaloCreek.Services
{
    public sealed class TmuxService : IDisposable
    {
        private const string LogCategory = "Tmux";
        private const string PsmuxExecutableName = "psmux";
        private const string PsmuxAttachScriptRelativePath = @"scripts\psmux_attach.bat";
        private const int SendKeysChunkLength = 4000;

        private readonly object _sessionOperationTasksLock = new();
        private readonly object _ownedSessionsLock = new();
        private readonly Dictionary<string, Task> _sessionOperationTasks = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ownedSessionIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _sessionWorkspacePaths = new(StringComparer.Ordinal);
        private bool _isDisposed;

        public TmuxService(AppCommonRuntime appCommonRuntime)
        {
            ArgumentNullException.ThrowIfNull(appCommonRuntime);
        }

        public Task LaunchAsync(TmuxLaunchRequest request, out string identifier)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspacePath);
            ArgumentException.ThrowIfNullOrWhiteSpace(request.ExecutableName);
            ArgumentNullException.ThrowIfNull(request.Arguments);

            var windowsWorkspacePath = PlatformInfrastructure.ConvertPathToWindows(request.WorkspacePath);
            var sessionIdentifier = CreateSessionIdentifier(windowsWorkspacePath);
            identifier = sessionIdentifier;
            var arguments = new[]
                {
                    "new-session",
                    "-d",
                    "-s",
                    sessionIdentifier,
                    "-c",
                    windowsWorkspacePath,
                    "--",
                    request.ExecutableName
                }
                .Concat(request.Arguments)
                .ToArray();

            return QueueSessionOperation(sessionIdentifier, () =>
            {
                RunMuxCommand(arguments, "launch psmux session");
                lock (_ownedSessionsLock)
                {
                    _ownedSessionIds.Add(sessionIdentifier);
                    _sessionWorkspacePaths[sessionIdentifier] = windowsWorkspacePath;
                }

                TryRunMuxCommand(new[] { "set-option", "-t", sessionIdentifier, "mouse", "on" }, out _);
                SetSessionMetadata(sessionIdentifier, windowsWorkspacePath, request.Title);
            });
        }

        public void Exit(string identifier)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
            QueueSessionOperation(identifier, () =>
            {
                TryRunMuxCommand(new[] { "kill-session", "-t", identifier }, out _);
                lock (_ownedSessionsLock)
                {
                    _ownedSessionIds.Remove(identifier);
                    _sessionWorkspacePaths.Remove(identifier);
                }
            });
        }

        public TerminalCommandSpec GetFrontClientStartupCommand(
            string initialIdentifier,
            string sessionTitle)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(initialIdentifier);
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionTitle);

            string workspacePath;
            lock (_ownedSessionsLock)
            {
                if (!_sessionWorkspacePaths.TryGetValue(initialIdentifier, out workspacePath!))
                {
                    throw new InvalidOperationException("Session workspace is unavailable.");
                }
            }

            var attachScriptPath = Path.Combine(
                AppContext.BaseDirectory,
                PsmuxAttachScriptRelativePath);
            if (!File.Exists(attachScriptPath))
            {
                throw new FileNotFoundException(
                    "psmux attach script is missing from app output.",
                    attachScriptPath);
            }

            return new TerminalWindowsCommandSpec(
                workspacePath,
                "HaloCreek - " + sessionTitle.Trim(),
                "cmd.exe",
                new[] { "/d", "/c", "call", attachScriptPath, "-t", initialIdentifier });
        }

        public Task SendMessageToSessionAsync(
            string identifier,
            string message)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
            ArgumentNullException.ThrowIfNull(message);

            if (string.IsNullOrWhiteSpace(message))
            {
                return Task.CompletedTask;
            }

            return QueueSessionOperation(identifier, () =>
                SendMessageToSessionCore(identifier, message));
        }

        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            WaitForSessionOperationsToComplete();
            string[] ownedSessionIds;
            lock (_ownedSessionsLock)
            {
                ownedSessionIds = _ownedSessionIds.ToArray();
                _ownedSessionIds.Clear();
            }

            foreach (var ownedSessionId in ownedSessionIds)
            {
                TryRunMuxCommand(new[] { "kill-session", "-t", ownedSessionId }, out _);
            }
        }

        private void SetSessionMetadata(
            string identifier,
            string workspacePath,
            string title)
        {
            TrySetSessionOption(identifier, "@halocreek.workspace", workspacePath);
            TrySetSessionOption(identifier, "@halocreek.startedAt", DateTimeOffset.Now.ToString("O"));
            if (!string.IsNullOrWhiteSpace(title))
            {
                TrySetSessionOption(identifier, "@halocreek.title", title.Trim());
            }
        }

        private void TrySetSessionOption(
            string identifier,
            string optionName,
            string optionValue)
        {
            TryRunMuxCommand(
                new[] { "set-option", "-q", "-t", identifier, optionName, optionValue },
                out _);
        }

        private void SendMessageToSessionCore(
            string identifier,
            string message)
        {
            var targetPane = identifier + ":0.0";
            // psmux truncates literal LF. Ctrl+J inserts a newline even after
            // one character, where Codex can interpret CR as a submission.
            var lines = message.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                if (index > 0)
                {
                    RunMuxCommand(new[] { "send-keys", "-t", targetPane, "C-j" }, "insert newline");
                }

                var line = lines[index];
                for (var offset = 0; offset < line.Length;)
                {
                    var length = Math.Min(SendKeysChunkLength, line.Length - offset);
                    if (offset + length < line.Length && char.IsHighSurrogate(line[offset + length - 1]))
                    {
                        length--;
                    }

                    // psmux 3.3.6 drops even literal arguments starting with '-'.
                    // Prefix those with Ctrl+E (move to end of line).
                    var chunk = line.Substring(offset, length);
                    if (chunk.StartsWith('-'))
                    {
                        chunk = "\u0005" + chunk;
                    }

                    RunMuxCommand(
                        new[] { "send-keys", "-l", "-t", targetPane, chunk },
                        "send literal keys to psmux session");
                    offset += length;
                }
            }

            // Ctrl+E ends Codex's paste burst before Enter in the same input stream.
            RunMuxCommand(
                new[] { "send-keys", "-t", targetPane, "C-e", "Enter" },
                "submit message to Codex");

            Log.Info(
                LogCategory,
                $"Sent message to psmux session with send-keys. Session={identifier}, Length={message.Length}");
        }

        private Task QueueSessionOperation(string identifier, Action operation)
        {
            return QueueSessionOperation<object?>(identifier, () =>
            {
                operation();
                return null;
            });
        }

        private Task<TResult> QueueSessionOperation<TResult>(string identifier, Func<TResult> operation)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
            ArgumentNullException.ThrowIfNull(operation);

            lock (_sessionOperationTasksLock)
            {
                _sessionOperationTasks.TryGetValue(identifier, out var previousTask);
                var task = Task.Run(() =>
                {
                    if (previousTask is not null)
                    {
                        WaitForTaskToComplete(previousTask);
                    }

                    return operation();
                });

                _sessionOperationTasks[identifier] = task;
                _ = task.ContinueWith(
                    completedTask => RemoveCompletedSessionOperation(identifier, completedTask),
                    TaskScheduler.Default);
                return task;
            }
        }

        private void RemoveCompletedSessionOperation(string identifier, Task completedTask)
        {
            lock (_sessionOperationTasksLock)
            {
                if (_sessionOperationTasks.TryGetValue(identifier, out var currentTask)
                    && ReferenceEquals(currentTask, completedTask))
                {
                    _sessionOperationTasks.Remove(identifier);
                }
            }
        }

        private void WaitForSessionOperationsToComplete()
        {
            Task[] tasks;
            lock (_sessionOperationTasksLock)
            {
                tasks = _sessionOperationTasks.Values.ToArray();
                _sessionOperationTasks.Clear();
            }

            foreach (var task in tasks)
            {
                WaitForTaskToComplete(task);
            }
        }

        private static void WaitForTaskToComplete(Task task)
        {
            try
            {
                task.Wait();
            }
            catch (AggregateException)
            {
                // Mux cleanup is best effort; callers continue after observing task failures.
            }
        }

        private void RunMuxCommand(
            IReadOnlyList<string> arguments,
            string operationName)
        {
            if (TryRunMuxCommand(arguments, out var output))
            {
                return;
            }

            var message = NormalizeProcessOutput(output);
            if (string.IsNullOrWhiteSpace(message))
            {
                message = "psmux command failed.";
            }

            throw new InvalidOperationException(
                "Failed to " + operationName + ": " + message);
        }

        private static bool TryRunMuxCommand(
            IReadOnlyList<string> arguments,
            out string output)
        {
            return PlatformInfrastructure.TryRunWindowsCommand(PsmuxExecutableName, arguments, out output);
        }

        private static string CreateSessionIdentifier(string workspacePath)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(workspacePath.Trim()));
            var workspaceHash = Convert.ToHexString(hash)[..12].ToLowerInvariant();
            var shortId = Guid.NewGuid().ToString("N")[..8];
            return "halocreek-" + workspaceHash + "-" + shortId;
        }

        private static IEnumerable<string> SplitProcessOutputLines(string output)
        {
            return NormalizeProcessOutput(output)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0);
        }

        private static string NormalizeProcessOutput(string output)
        {
            return output.Replace("\0", string.Empty).Trim();
        }
    }
}
