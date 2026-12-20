using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using com.espertech.esper.common.@internal.statement.dispatch;
using com.espertech.esper.compat.logging;

using NUnit.Framework;

/// <summary>
/// Installs a recording log factory for the whole test assembly, before any runtime is created. The engine
/// holds its loggers in static fields, so the factory has to be in place before those types are first used.
/// Warnings are kept for tests to read; every other level is off, except while a test turns Info on for the dispatch
/// service. Declared outside any
/// namespace so that it applies to all tests of the assembly.
/// </summary>
[SetUpFixture]
public class SendPathLogSetup
{
    private static volatile bool _dispatchInfoEnabled;

    [ThreadStatic]
    private static List<string> _record;

    private Func<Type, ILog> _previousFactory;

    /// <summary>
    /// Every warning logged by a logger of this assembly's run.
    /// </summary>
    internal static readonly ConcurrentQueue<string> Warnings = new ConcurrentQueue<string>();

    [OneTimeSetUp]
    public void InstallLogFactory()
    {
        _previousFactory = LogManager.FactoryLoggerFromType;
        LogManager.FactoryLoggerFromType = type => new RecordingLog(type == typeof(DispatchService));
    }

    [OneTimeTearDown]
    public void RestoreLogFactory()
    {
        LogManager.FactoryLoggerFromType = _previousFactory;
    }

    /// <summary>
    /// Turns Info on for the dispatch service and records, on the calling thread, what it logs.
    /// </summary>
    internal static List<string> StartRecording()
    {
        _record = new List<string>();
        _dispatchInfoEnabled = true;
        return _record;
    }

    internal static void StopRecording()
    {
        _dispatchInfoEnabled = false;
        _record = null;
    }

    /// <summary>
    /// Adds a line of the test's own to the record of the calling thread.
    /// </summary>
    internal static void Mark(string line)
    {
        _record?.Add(line);
    }

    private class RecordingLog : ILog
    {
        private readonly bool _isDispatchService;

        public RecordingLog(bool isDispatchService)
        {
            _isDispatchService = isDispatchService;
        }

        public bool IsDebugEnabled => false;
        public bool IsInfoEnabled => _isDispatchService && _dispatchInfoEnabled;
        public bool IsWarnEnabled => true;
        public bool IsErrorEnabled => false;
        public bool IsFatalEnabled => false;

        public void Info(string message)
        {
            if (IsInfoEnabled) {
                Mark(message);
            }
        }

        public void Info(string messageFormat, params object[] args)
        {
            if (IsInfoEnabled) {
                Mark(string.Format(messageFormat, args));
            }
        }

        public void Info(string message, Exception e)
        {
            if (IsInfoEnabled) {
                Mark(message);
            }
        }

        public void Debug(string message)
        {
        }

        public void Debug(string messageFormat, params object[] args)
        {
        }

        public void Debug(string message, Exception e)
        {
        }

        public void Warn(string message)
        {
            Warnings.Enqueue(message);
        }

        public void Warn(string messageFormat, params object[] args)
        {
            // some warnings use "{}" placeholders, which string.Format refuses; the logger must not throw
            try {
                Warnings.Enqueue(string.Format(messageFormat, args));
            }
            catch (FormatException) {
                Warnings.Enqueue(messageFormat + " " + string.Join(" ", args));
            }
        }

        public void Warn(string message, Exception e)
        {
            Warnings.Enqueue(message + " " + e?.Message);
        }

        public void Error(string message)
        {
        }

        public void Error(string messageFormat, params object[] args)
        {
        }

        public void Error(string message, Exception e)
        {
        }

        public void Fatal(string message)
        {
        }

        public void Fatal(string messageFormat, params object[] args)
        {
        }

        public void Fatal(string message, Exception e)
        {
        }
    }
}
