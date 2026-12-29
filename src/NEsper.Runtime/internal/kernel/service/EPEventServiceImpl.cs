///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Xml;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration.runtime;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.common.@internal.collection;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.common.@internal.@event.arr;
using com.espertech.esper.common.@internal.@event.avro;
using com.espertech.esper.common.@internal.@event.bean.core;
using com.espertech.esper.common.@internal.@event.core;
using com.espertech.esper.common.@internal.@event.json.compiletime;
using com.espertech.esper.common.@internal.@event.json.core;
using com.espertech.esper.common.@internal.@event.map;
using com.espertech.esper.common.@internal.@event.util;
using com.espertech.esper.common.@internal.@event.xml;
using com.espertech.esper.common.@internal.filtersvc;
using com.espertech.esper.common.@internal.schedule;
using com.espertech.esper.common.@internal.statement.insertintolatch;
using com.espertech.esper.runtime.@internal.timer;
using com.espertech.esper.common.@internal.util;
using com.espertech.esper.compat;
using com.espertech.esper.compat.collections;
using com.espertech.esper.compat.diagnostics;
using com.espertech.esper.compat.logging;
using com.espertech.esper.compat.threading.threadlocal;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.@internal.kernel.thread;
using com.espertech.esper.runtime.@internal.metrics.instrumentation;
using com.espertech.esper.runtime.@internal.schedulesvcimpl;
using com.espertech.esper.runtime.@internal.statementlifesvc;

using static com.espertech.esper.runtime.@internal.kernel.service.EPEventServiceHelper;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
	/// <summary>
	/// Implements runtime interface. Also accepts timer callbacks for synchronizing time events with regular events
	/// sent in.
	/// </summary>
	public class EPEventServiceImpl : EPEventServiceSPI,
		InternalEventRouteDest,
		ITimerCallback,
		EPRuntimeEventProcessWrapped,
		EPEventServiceQueueProcessor
	{
		private static readonly ILog Log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

		/// <summary>What became of a filter match.</summary>
		internal enum FilterMatchOutcome
		{
			/// <summary>The event was given to the statement, also when that threw an exception.</summary>
			DELIVERED,

			/// <summary>The event was matched before the filters changed, and this was dealt with.</summary>
			HANDLED,

			/// <summary>The event was matched before the filters changed, and must be evaluated again.</summary>
			STALE
		}

		private EPServicesContext _services;
		private bool _inboundThreading;
		private bool _routeThreading;
		private bool _timerThreading;
		private bool _isUsingExternalClocking;
		private bool _isPrioritized;
		private volatile UnmatchedListener _unmatchedListener;
		private AtomicLong _routedInternal;
		private AtomicLong _routedExternal;
		private InternalEventRouter _internalEventRouter;
		private IThreadLocal<EPEventServiceThreadLocalEntry> _threadLocals;

		/// <summary>
		/// Constructor.
		/// </summary>
		/// <param name="services">references to services</param>
		public EPEventServiceImpl(EPServicesContext services)
		{
			this._services = services;
			_inboundThreading = services.ThreadingService.IsInboundThreading;
			_routeThreading = services.ThreadingService.IsRouteThreading;
			_timerThreading = services.ThreadingService.IsTimerThreading;
			
			ConfigurationRuntime runtimeConfig = services.RuntimeSettingsService.ConfigurationRuntime;
			_isUsingExternalClocking = !this._services.RuntimeSettingsService.ConfigurationRuntime.Threading.IsInternalTimerEnabled;
			_isPrioritized = services.RuntimeSettingsService.ConfigurationRuntime.Execution.IsPrioritized;
			_routedInternal = new AtomicLong();
			_routedExternal = new AtomicLong();

			InitThreadLocals();

			services.ThreadingService.InitThreading(RuntimeURI, services);
		}

		public EPServicesContext Services => _services;

		/// <summary>
		/// Sets the route for events to use
		/// </summary>
		/// <value>router</value>
		public InternalEventRouter InternalEventRouter {
			get => this._internalEventRouter;
			set => this._internalEventRouter = value;
		}

		public long RoutedInternal => _routedInternal.Get();

		public long RoutedExternal => _routedExternal.Get();

		public void TimerCallback()
		{
			var msec = _services.TimeSourceService.TimeMillis;

			if ((ExecutionPathDebugLog.IsDebugEnabled) && (Log.IsDebugEnabled && (ExecutionPathDebugLog.IsTimerDebugEnabled))) {
				Log.Debug(".timerCallback Evaluating scheduled callbacks, time is " + msec);
			}

			AdvanceTime(msec);
		}

		public void SendEventAvro(
			object avroGenericDataDotRecord,
			string avroEventTypeName)
		{
			if (avroGenericDataDotRecord == null) {
				throw new ArgumentException("Invalid null event object");
			}

			if ((ExecutionPathDebugLog.IsDebugEnabled) && (Log.IsDebugEnabled)) {
				Log.Debug(".sendMap Processing event " + avroGenericDataDotRecord);
			}

			if (_inboundThreading) {
				_services.ThreadingService.SubmitInbound(new InboundUnitSendAvro(avroGenericDataDotRecord, avroEventTypeName, this, _services));
			}
			else {
				var eventBean = WrapEventAvro(avroGenericDataDotRecord, avroEventTypeName);
				ProcessWrappedEvent(eventBean);
			}
		}

		public void SendEventJson(
			string json,
			string jsonEventTypeName)
		{
			if (json == null) {
				throw new ArgumentException("Invalid null event object");
			}

			if ((ExecutionPathDebugLog.IsDebugEnabled) && (Log.IsDebugEnabled)) {
				Log.Debug(".sendEventJson Processing event " + json);
			}

			if (_inboundThreading) {
				_services.ThreadingService.SubmitInbound(
					new InboundUnitSendJson(json, jsonEventTypeName, this, _services));
			}
			else {
				var eventBean = WrapEventJson(json, jsonEventTypeName);
				ProcessWrappedEvent(eventBean);
			}
		}

		public void SendEventBean(
			object theEvent,
			string eventTypeName)
		{
			if (theEvent == null) {
				Log.Error(".sendEvent Null object supplied");
				return;
			}

			if ((ExecutionPathDebugLog.IsDebugEnabled) && (Log.IsDebugEnabled)) {
				Log.Debug(".sendEvent Processing event " + theEvent);
			}

			if (_inboundThreading) {
				_services.ThreadingService.SubmitInbound(
					new InboundUnitSendEvent(theEvent, eventTypeName, this, _services));
			}
			else {
				var eventBean = _services.EventTypeResolvingBeanFactory.AdapterForBean(theEvent, eventTypeName);
				ProcessWrappedEvent(eventBean);
			}
		}

		public void AdvanceTime(long time)
		{
			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QStimulantTime(_services.SchedulingService.Time, time, time, false, null, _services.RuntimeURI);
			}

			_services.SchedulingService.Time = time;

			_services.MetricReportingService.ProcessTimeEvent(time);

			ProcessSchedule(time);

			// Let listeners know of results
			Dispatch();

			// Work off the event queue if any events accumulated in there via a route()
			ProcessThreadWorkQueue();

			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().AStimulantTime();
			}
		}

		public void AdvanceTimeSpan(long targetTime)
		{
			AdvanceTimeSpanInternal(targetTime, null);
		}

		public void AdvanceTimeSpan(
			long targetTime,
			long resolution)
		{
			AdvanceTimeSpanInternal(targetTime, resolution);
		}

		public long? NextScheduledTime => _services.SchedulingServiceSPI.NearestTimeHandle;

		private void AdvanceTimeSpanInternal(
			long targetTime,
			long? optionalResolution)
		{
			var currentTime = _services.SchedulingService.Time;

			while (currentTime < targetTime) {

				if ((optionalResolution != null) && (optionalResolution > 0)) {
					currentTime += optionalResolution.Value;
				}
				else {
					long? nearest = _services.SchedulingServiceSPI.NearestTimeHandle;
					if (nearest == null) {
						currentTime = targetTime;
					}
					else {
						currentTime = nearest.Value;
					}
				}

				if (currentTime > targetTime) {
					currentTime = targetTime;
				}

				if (InstrumentationHelper.ENABLED) {
					InstrumentationHelper.Get()
						.QStimulantTime(_services.SchedulingService.Time, currentTime, targetTime, true, optionalResolution, _services.RuntimeURI);
				}

				_services.SchedulingService.Time = currentTime;

				ProcessSchedule(currentTime);

				// Let listeners know of results
				Dispatch();

				// Work off the event queue if any events accumulated in there via a route()
				ProcessThreadWorkQueue();

				if (InstrumentationHelper.ENABLED) {
					InstrumentationHelper.Get().AStimulantTime();
				}
			}

			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().AStimulantTime();
			}
		}

		public void SendEventXMLDOM(
			XmlNode node,
			string eventTypeName)
		{
			if (node == null) {
				Log.Error(".sendEvent Null object supplied");
				return;
			}

			// Process event
			if (_inboundThreading) {
				_services.ThreadingService.SubmitInbound(
					new InboundUnitSendDOM(node, eventTypeName, this, _services));
			}
			else {
				var eventBean = WrapEventBeanXMLDOM(node, eventTypeName);
				ProcessWrappedEvent(eventBean);
			}
		}

		public void SendEventObjectArray(
			object[] propertyValues,
			string eventTypeName)
		{
			if (propertyValues == null) {
				throw new ArgumentException("Invalid null event object");
			}

			if ((ExecutionPathDebugLog.IsDebugEnabled) && (Log.IsDebugEnabled)) {
				Log.Debug(".sendEventObjectArray Processing event " + propertyValues.RenderAny());
			}

			if (_inboundThreading) {
				_services.ThreadingService.SubmitInbound(
					new InboundUnitSendObjectArray(propertyValues, eventTypeName, this, _services));
			}
			else {
				var eventBean = WrapEventObjectArray(propertyValues, eventTypeName);
				ProcessWrappedEvent(eventBean);
			}
		}

		public void SendEventMap(
			IDictionary<string, object> map,
			string mapEventTypeName)
		{
			if (map == null) {
				throw new ArgumentException("Invalid null event object");
			}

			if ((ExecutionPathDebugLog.IsDebugEnabled) && (Log.IsDebugEnabled)) {
				Log.Debug(".sendMap Processing event " + map);
			}

			if (_inboundThreading) {
				_services.ThreadingService.SubmitInbound(
					new InboundUnitSendMap(map, mapEventTypeName, this, _services));
			}
			else {
				var eventBean = WrapEventMap(map, mapEventTypeName);
				ProcessWrappedEvent(eventBean);
			}
		}

		public void RouteEventBean(EventBean theEvent)
		{
			_threadLocals.GetOrCreate().WorkQueue.Add(theEvent);
		}

		// Internal route of events via insert-into, holds a statement lock
		public void Route(
			EventBean theEvent,
			EPStatementHandle epStatementHandle,
			bool addToFront,
			int precedence)
		{
			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QRouteBetweenStmt(theEvent, epStatementHandle, addToFront);
			}

			if (theEvent is NaturalEventBean) {
				theEvent = ((NaturalEventBean) theEvent).OptionalSynthetic;
			}

			_routedInternal.IncrementAndGet();

			var threadWorkQueue = _threadLocals.GetOrCreate().WorkQueue;
			threadWorkQueue.Add(theEvent, epStatementHandle, addToFront, precedence);

			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().ARouteBetweenStmt();
			}
		}

		public void ProcessWrappedEvent(EventBean eventBean)
		{
			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QStimulantEvent(eventBean, _services.RuntimeURI);
			}

			var tlEntry = _threadLocals.GetOrCreate();
			if (_internalEventRouter.HasPreprocessing) {
				eventBean = _internalEventRouter.Preprocess(eventBean, tlEntry.ExprEvaluatorContext, InstrumentationHelper.Get());
				if (eventBean == null) {
					return;
				}
			}

			// Acquire main processing lock which locks out statement management
			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QEvent(eventBean, _services.RuntimeURI, true);
			}

			using (_services.EventProcessingRWLock.ReadLock.AcquireScope()) {
				try {
					ProcessMatches(eventBean);
				}
				catch (EPException) {
					tlEntry.MatchesArrayThreadLocal.Clear();
					throw;
				}
				catch (Exception ex) {
					tlEntry.MatchesArrayThreadLocal.Clear();
					throw new EPException(ex);
				}
				finally {
					if (InstrumentationHelper.ENABLED) {
						InstrumentationHelper.Get().AEvent();
					}
				}
			}

			// Dispatch results to listeners
			// Done outside of the read-lock to prevent lockups when listeners create statements
			Dispatch();

			// Work off the event queue if any events accumulated in there via a route() or insert-into
			ProcessThreadWorkQueue();

			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().AStimulantEvent();
			}
		}

		/// <summary>
		/// Works off the thread's work queue.
		/// </summary>
		public void ProcessThreadWorkQueue()
		{
			var queues = _threadLocals.GetOrCreate().WorkQueue;

			if (queues.IsFrontEmpty) {
				var haveDispatched = _services.NamedWindowDispatchService.Dispatch();
				if (haveDispatched) {
					// Dispatch results to listeners
					Dispatch();

					if (!queues.IsFrontEmpty) {
						ProcessThreadWorkQueueFront(queues);
					}
				}
			}
			else {
				ProcessThreadWorkQueueFront(queues);
			}

			while (queues.ProcessBack(this)) {
				var haveDispatched = _services.NamedWindowDispatchService.Dispatch();
				if (haveDispatched) {
					Dispatch();
				}

				if (!queues.IsFrontEmpty) {
					ProcessThreadWorkQueueFront(queues);
				}
			}
		}

		private void ProcessThreadWorkQueueFront(WorkQueue queues)
		{
			while (queues.ProcessFront(this)) {
				var haveDispatched = _services.NamedWindowDispatchService.Dispatch();
				if (haveDispatched) {
					Dispatch();
				}
			}
		}

		public void ProcessThreadWorkQueueLatchedWait(InsertIntoLatchWait insertIntoLatch)
		{
			// wait for the latch to complete
			var eventBean = insertIntoLatch.Await();

			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QEvent(eventBean, _services.RuntimeURI, false);
			}

			try {
				using (_services.EventProcessingRWLock.ReadLock.AcquireScope()) {
					try {
						ProcessMatches(eventBean);
					}
					catch (Exception) {
						_threadLocals.GetOrCreate().MatchesArrayThreadLocal.Clear();
						throw;
					}
					finally {
						insertIntoLatch.Done();
					}
				}
			}
			finally {
				if (InstrumentationHelper.ENABLED) {
					InstrumentationHelper.Get().AEvent();
				}
			}

			Dispatch();
		}

		public void ProcessThreadWorkQueueLatchedSpin(InsertIntoLatchSpin insertIntoLatch)
		{
			// wait for the latch to complete
			var eventBean = insertIntoLatch.Await();

			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QEvent(eventBean, _services.RuntimeURI, false);
			}

			try {
				using (_services.EventProcessingRWLock.ReadLock.AcquireScope()) {
					try {
						ProcessMatches(eventBean);
					}
					catch (Exception) {
						_threadLocals.GetOrCreate().MatchesArrayThreadLocal.Clear();
						throw;
					}
					finally {
						insertIntoLatch.Done();
					}
				}
			}
			finally {
				if (InstrumentationHelper.ENABLED) {
					InstrumentationHelper.Get().AEvent();
				}
			}

			Dispatch();
		}

		public void ProcessThreadWorkQueueUnlatched(object item)
		{
			EventBean eventBean;
			if (item is EventBean) {
				eventBean = (EventBean) item;
			}
			else {
				throw new IllegalStateException("Unexpected item type " + item + " in queue");
			}

			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QEvent(eventBean, _services.RuntimeURI, false);
			}

			try {
				using (_services.EventProcessingRWLock.ReadLock.AcquireScope()) {
					try {
						ProcessMatches(eventBean);
					}
					catch (Exception) {
						_threadLocals.GetOrCreate().MatchesArrayThreadLocal.Clear();
						throw;
					}
				}
			}
			finally {
				if (InstrumentationHelper.ENABLED) {
					InstrumentationHelper.Get().AEvent();
				}
			}

			Dispatch();
		}

		protected void ProcessMatches(EventBean theEvent)
		{
			// get matching filters
			var tlEntry = _threadLocals.GetOrCreate();
			var matches = tlEntry.MatchesArrayThreadLocal;
			var ctx = tlEntry.ExprEvaluatorContext;
			var version = _services.FilterService.Evaluate(theEvent, matches, ctx);

			if (ThreadLogUtil.ENABLED_TRACE) {
				ThreadLogUtil.Trace("Found matches for underlying ", matches.Count, theEvent.Underlying);
			}

			if (matches.Count == 0) {
				if (_unmatchedListener != null) {
					_services.EventProcessingRWLock.ReadLock.Release(); // Allow listener to create new statements
					try {
						_unmatchedListener.Invoke(theEvent);
					}
					catch (Exception ex) {
						Log.Error("Exception thrown by unmatched listener: " + ex.Message, ex);
					}
					finally {
						// acquire read lock for release by caller (discard struct scope — outer scope disposes)
						_ = _services.EventProcessingRWLock.ReadLock.AcquireScope();
					}
				}

				return;
			}

			var stmtCallbacks = tlEntry.MatchesPerStmtThreadLocal;
			var matchArray = matches.Array;
			var entryCount = matches.Count;

			for (var i = 0; i < entryCount; i++) {
				var handleCallback = (EPStatementHandleCallbackFilter) matchArray[i];
				if (handleCallback == null) {
					// processed together with an earlier match
					continue;
				}

				var handle = handleCallback.AgentInstanceHandle;

				// Self-joins require that the internal dispatch happens after all streams are evaluated.
				// Priority or preemptive settings also require special ordering.
				if (handle.IsCanSelfJoin || _isPrioritized) {
					var callbacks = stmtCallbacks.Get(handle);
					if (callbacks == null) {
						stmtCallbacks.Put(handle, handleCallback.FilterCallback);
					}
					else if (callbacks is ArrayDeque<FilterHandleCallback>) {
						var q = (ArrayDeque<FilterHandleCallback>) callbacks;
						q.Add(handleCallback.FilterCallback);
					}
					else {
						ArrayDeque<FilterHandleCallback> q = new ArrayDeque<FilterHandleCallback>();
						q.Add((FilterHandleCallback) callbacks);
						q.Add(handleCallback.FilterCallback);
						stmtCallbacks.Put(handle, q);
					}

					continue;
				}

				if (handle.IsProcessMatchesTogether &&
				    ProcessMatchesTogether(handle, matchArray, i, entryCount, theEvent, version)) {
					continue;
				}

				if (handle.StatementHandle.MetricsHandle.IsEnabled) {
					var performanceMetrics = ProcessStatementFilterSingleWithMetrics(handle, handleCallback, theEvent, version);
					_services.MetricReportingService.AccountTime(handle.StatementHandle.MetricsHandle, performanceMetrics, 1);
				}
				else {
					if (_routeThreading) {
						_services.ThreadingService.SubmitRoute(new RouteUnitSingle(this, handleCallback, theEvent, version));
					}
					else {
						ProcessStatementFilterSingle(handle, handleCallback, theEvent, version);
					}
				}
			}

			matches.Clear();
			if (stmtCallbacks.IsEmpty()) {
				return;
			}

			foreach (var entry in stmtCallbacks) {
				var handle = entry.Key;
				var callbackList = entry.Value;

				if (handle.StatementHandle.MetricsHandle.IsEnabled) {
					var size = 1;
					if (callbackList is ICollection<object>) {
						size = ((ICollection<object>) callbackList).Count;
					}

					var metrics = ProcessStatementFilterMultipleWithMetrics(handle, callbackList, theEvent, version, size);
					_services.MetricReportingService.AccountTime(handle.StatementHandle.MetricsHandle, metrics, size);
				}
				else {
					if (_routeThreading) {
						_services.ThreadingService.SubmitRoute(new RouteUnitMultiple(this, callbackList, theEvent, handle, version));
					}
					else {
						ProcessStatementFilterMultiple(handle, callbackList, theEvent, version);
					}
				}

				if (_isPrioritized && handle.IsPreemptive) {
					break;
				}
			}

			stmtCallbacks.Clear();
		}

		/// <summary>
		/// Processes all matches of one event for an overlapping context at the place of the first one.
		/// <para />
		/// This differs from Esper for Java on purpose. There the start and the ends that one event causes are
		/// processed separately, and the event is evaluated again after each change to the context's filters, so
		/// that one event can start many partitions. Here the matches are fixed before any partition starts or
		/// ends, so that the event starts one partition and ends those that it matches, and never the one that it
		/// starts. A statement of a partition that ends may therefore not receive the event that ends it, when the
		/// statement was matched after the context's first match.
		/// </summary>
		/// <param name="handle">handle of the context's own statement</param>
		/// <param name="matchArray">matches of the event; the later ones for the handle are set to null</param>
		/// <param name="first">index of the first match for the handle</param>
		/// <param name="entryCount">number of matches</param>
		/// <param name="theEvent">event to process</param>
		/// <param name="version">filter version</param>
		/// <returns>false, with nothing processed, when there is one match only</returns>
		private bool ProcessMatchesTogether(
			EPStatementAgentInstanceHandle handle,
			object[] matchArray,
			int first,
			int entryCount,
			EventBean theEvent,
			long version)
		{
			ArrayDeque<FilterHandleCallback> callbacks = null;
			for (var i = first + 1; i < entryCount; i++) {
				var later = (EPStatementHandleCallbackFilter) matchArray[i];
				if (later == null || !ReferenceEquals(later.AgentInstanceHandle, handle)) {
					continue;
				}

				if (callbacks == null) {
					callbacks = new ArrayDeque<FilterHandleCallback>(4);
					callbacks.Add(((EPStatementHandleCallbackFilter) matchArray[first]).FilterCallback);
				}

				callbacks.Add(later.FilterCallback);
				matchArray[i] = null;
			}

			if (callbacks == null) {
				return false;
			}

			if (handle.StatementHandle.MetricsHandle.IsEnabled) {
				var metrics = ProcessStatementFilterMultipleWithMetrics(handle, callbacks, theEvent, version, callbacks.Count);
				_services.MetricReportingService.AccountTime(handle.StatementHandle.MetricsHandle, metrics, callbacks.Count);
			}
			else if (_routeThreading) {
				_services.ThreadingService.SubmitRoute(new RouteUnitMultiple(this, callbacks, theEvent, handle, version));
			}
			else {
				ProcessStatementFilterMultiple(handle, callbacks, theEvent, version);
			}

			return true;
		}

		// The lambda is here, and not in ProcessMatches, because its closure would be allocated there for every
		// event, also when metrics are off.
		private PerformanceMetrics ProcessStatementFilterSingleWithMetrics(
			EPStatementAgentInstanceHandle handle,
			EPStatementHandleCallbackFilter handleCallback,
			EventBean theEvent,
			long version)
		{
			return PerformanceMetricsHelper.Call(
				() => ProcessStatementFilterSingle(handle, handleCallback, theEvent, version));
		}

		// Separate from ProcessMatches for the same reason.
		private PerformanceMetrics ProcessStatementFilterMultipleWithMetrics(
			EPStatementAgentInstanceHandle handle,
			object callbackList,
			EventBean theEvent,
			long version,
			int size)
		{
			return PerformanceMetricsHelper.Call(
				() => ProcessStatementFilterMultiple(handle, callbackList, theEvent, version), size);
		}

		/// <summary>
		/// Processing multiple filter matches for a statement.
		/// </summary>
		/// <param name="handle">statement handle</param>
		/// <param name="callbackList">object containing callbacks</param>
		/// <param name="theEvent">to process</param>
		/// <param name="version">filter version</param>
		public void ProcessStatementFilterMultiple(
			EPStatementAgentInstanceHandle handle,
			object callbackList,
			EventBean theEvent,
			long version)
		{
			if (ProcessMultiple(handle, callbackList, theEvent, version, false) == FilterMatchOutcome.STALE) {
				EvaluateAfterRelease(handle, theEvent);
			}
		}

		private FilterMatchOutcome ProcessMultiple(
			EPStatementAgentInstanceHandle handle,
			object callbackList,
			EventBean theEvent,
			long version,
			bool isReevaluation)
		{
			var outcome = FilterMatchOutcome.DELIVERED;
			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QEventCP(theEvent, handle, _services.SchedulingService.Time);
			}

			var isReportingException = false;
			handle.StatementAgentInstanceLock.EnterWriteLock();
			try {
				if (handle.HasVariables) {
					_services.VariableManagementService.SetLocalVersion();
				}

				if (!handle.IsCurrentFilter(version)) {
					outcome = FilterMatchOutcome.HANDLED;
					if (handle.FilterFaultHandler == null || !handle.FilterFaultHandler.HandleFilterFault(theEvent, version)) {
						if (isReevaluation || handle.IsDestroyed) {
							// the caller evaluates again, after the lock is released
							outcome = FilterMatchOutcome.STALE;
						}
						else {
							// The lock of a live partition stays held, so that no other thread changes the
							// partition, or allocates one for this event, before the event is evaluated again.
							EvaluateUntilCurrent(handle, theEvent);
						}
					}
				}
				else {
					if (callbackList is ICollection<FilterHandleCallback>) {
						var callbacks = (ICollection<FilterHandleCallback>) callbackList;
						if (handle.IsProcessMatchesTogether) {
							// a partition that fails to start or end must not keep the others from ending
							foreach (var callback in callbacks) {
								try {
									callback.MatchFound(theEvent, callbacks);
								}
								catch (Exception ex) {
									isReportingException = true;
									_services.ExceptionHandlingService.HandleException(ex, handle, ExceptionHandlerExceptionType.PROCESS, theEvent);
									isReportingException = false;
								}
							}
						}
						else {
							handle.MultiMatchHandler.Handle(callbacks, theEvent);
						}
					}
					else {
						var single = (FilterHandleCallback) callbackList;
						single.MatchFound(theEvent, null);
					}

					// internal join processing, if applicable
					handle.InternalDispatch();
				}
			}
			catch (Exception ex) when (!isReportingException) {
				_services.ExceptionHandlingService.HandleException(ex, handle, ExceptionHandlerExceptionType.PROCESS, theEvent);
			}
			finally {
				if (handle.HasTableAccess) {
					_services.TableExprEvaluatorContext.ReleaseAcquiredLocks();
				}

				handle.StatementAgentInstanceLock.ReleaseWriteLock();
				if (InstrumentationHelper.ENABLED) {
					InstrumentationHelper.Get().AEventCP();
				}
			}

			return outcome;
		}

		/// <summary>
		/// Process a single match.
		/// </summary>
		/// <param name="handle">statement</param>
		/// <param name="handleCallback">callback</param>
		/// <param name="theEvent">event to indicate</param>
		/// <param name="version">filter version</param>
		public void ProcessStatementFilterSingle(
			EPStatementAgentInstanceHandle handle,
			EPStatementHandleCallbackFilter handleCallback,
			EventBean theEvent,
			long version)
		{
			if (ProcessSingle(handle, handleCallback, theEvent, version, false) == FilterMatchOutcome.STALE) {
				EvaluateAfterRelease(handle, theEvent);
			}
		}

		private FilterMatchOutcome ProcessSingle(
			EPStatementAgentInstanceHandle handle,
			EPStatementHandleCallbackFilter handleCallback,
			EventBean theEvent,
			long version,
			bool isReevaluation)
		{
			var outcome = FilterMatchOutcome.DELIVERED;
			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QEventCP(theEvent, handle, _services.SchedulingService.Time);
			}

			handle.StatementAgentInstanceLock.EnterWriteLock();
			try {
				if (handle.HasVariables) {
					_services.VariableManagementService.SetLocalVersion();
				}

				if (!handle.IsCurrentFilter(version)) {
					outcome = FilterMatchOutcome.HANDLED;
					if (handle.FilterFaultHandler == null || !handle.FilterFaultHandler.HandleFilterFault(theEvent, version)) {
						if (isReevaluation || handle.IsDestroyed) {
							// the caller evaluates again, after the lock is released
							outcome = FilterMatchOutcome.STALE;
						}
						else {
							// The lock of a live partition stays held, so that no other thread changes the
							// partition, or allocates one for this event, before the event is evaluated again.
							EvaluateUntilCurrent(handle, theEvent);
						}
					}
				}
				else {
					handleCallback.FilterCallback.MatchFound(theEvent, null);
				}

				// internal join processing, if applicable
				handle.InternalDispatch();
			}
			catch (Exception ex) {
				_services.ExceptionHandlingService.HandleException(ex, handle, ExceptionHandlerExceptionType.PROCESS, theEvent);
			}
			finally {
				if (handle.HasTableAccess) {
					_services.TableExprEvaluatorContext.ReleaseAcquiredLocks();
				}

				handleCallback.AgentInstanceHandle.StatementAgentInstanceLock.ReleaseWriteLock();
				if (InstrumentationHelper.ENABLED) {
					InstrumentationHelper.Get().AEventCP();
				}
			}

			return outcome;
		}

		/// <summary>
		/// Evaluates the filters of a statement again for an event that was matched before the filters changed, and
		/// processes the matches, until none of them is stale.
		/// <para />
		/// This differs from Esper for Java on purpose. Esper for Java gives up after 10 evaluations and drops the
		/// event without an error; here the event is evaluated until it is current, because a partition that restarts
		/// often must not lose events. It is a loop, so that neither the stack nor the locks held grow with the
		/// number of filter changes: each match is processed under its own lock, released before the next.
		/// </summary>
		/// <param name="faultingHandle">handle whose match was stale</param>
		/// <param name="theEvent">to process</param>
		private void EvaluateUntilCurrent(
			EPStatementAgentInstanceHandle faultingHandle,
			EventBean theEvent)
		{
			var matches = new ArrayDeque<FilterHandle>();
			var delivered = new List<KeyValuePair<EPStatementAgentInstanceHandle, FilterHandleCallback>>();

			// By handle, the callbacks that are still due the event. The first evaluation from which a handle gets a
			// delivery decides them: a filter that appears later was added by that delivery or by a change that comes
			// after it, and must not get the event. By reference, since a new partition may reuse the id of an ended one.
			IDictionary<EPStatementAgentInstanceHandle, ISet<FilterHandleCallback>> due = null;

			long? previousVersion = null;
			while (true) {
				matches.Clear();
				delivered.Clear();
				var version = _services.FilterService.Evaluate(
					theEvent,
					matches,
					faultingHandle.StatementId,
					_threadLocals.GetOrCreate().ExprEvaluatorContext);

				var staleHandle = ProcessEvaluated(matches, theEvent, version, due, delivered);
				if (staleHandle == null) {
					return;
				}

				if (version == previousVersion) {
					// The filters did not change since the previous evaluation, so another one cannot differ. Checked
					// after processing, as the filter version check corrects a rolled-over version on the first look.
					Log.Warn(
						"Event not delivered to statement '" + staleHandle.StatementHandle.StatementName +
						"' of deployment '" + staleHandle.StatementHandle.DeploymentId +
						"' context partition " + staleHandle.AgentInstanceId +
						": a filter remains registered that is not current");
					return;
				}

				previousVersion = version;

				foreach (var delivery in delivered) {
					due ??= new Dictionary<EPStatementAgentInstanceHandle, ISet<FilterHandleCallback>>(ReferenceEqualityComparer.Instance);
					if (!due.TryGetValue(delivery.Key, out var callbacks)) {
						callbacks = new HashSet<FilterHandleCallback>(ReferenceEqualityComparer.Instance);
						due[delivery.Key] = callbacks;

						// no callback means that all matches of the handle were delivered together
						if (delivery.Value != null) {
							foreach (var filterHandle in matches) {
								var match = (EPStatementHandleCallbackFilter) filterHandle;
								if (ReferenceEquals(match.AgentInstanceHandle, delivery.Key)) {
									callbacks.Add(match.FilterCallback);
								}
							}
						}
					}

					callbacks.Remove(delivery.Value);
				}
			}
		}

		/// <summary>
		/// Processes the matches of one evaluation of a statement's filters.
		/// </summary>
		/// <param name="matches">matches for the statement</param>
		/// <param name="theEvent">to process</param>
		/// <param name="version">filter version of the evaluation</param>
		/// <param name="due">callbacks still due the event, for handles that had a delivery before, or null</param>
		/// <param name="delivered">receives the deliveries; the callback is null for all matches of the handle</param>
		/// <returns>a handle whose match is stale, or null if there is none</returns>
		private EPStatementAgentInstanceHandle ProcessEvaluated(
			ArrayDeque<FilterHandle> matches,
			EventBean theEvent,
			long version,
			IDictionary<EPStatementAgentInstanceHandle, ISet<FilterHandleCallback>> due,
			ICollection<KeyValuePair<EPStatementAgentInstanceHandle, FilterHandleCallback>> delivered)
		{
			EPStatementAgentInstanceHandle staleHandle = null;
			IDictionary<EPStatementAgentInstanceHandle, object> stmtCallbacks = null;

			foreach (var filterHandle in matches) {
				var handleCallback = (EPStatementHandleCallbackFilter) filterHandle;
				var handle = handleCallback.AgentInstanceHandle;

				if (matches.Count > 1 && (handle.IsCanSelfJoin || handle.IsProcessMatchesTogether || _isPrioritized)) {
					if (stmtCallbacks == null) {
						if (_isPrioritized) {
							stmtCallbacks = new SortedDictionary<EPStatementAgentInstanceHandle, object>(EPStatementAgentInstanceHandleComparer.INSTANCE);
						}
						else {
							stmtCallbacks = new Dictionary<EPStatementAgentInstanceHandle, object>();
						}
					}

					var callbacks = stmtCallbacks.Get(handle);
					if (callbacks == null) {
						stmtCallbacks.Put(handle, handleCallback.FilterCallback);
					}
					else if (callbacks is ArrayDeque<FilterHandleCallback>) {
						var q = (ArrayDeque<FilterHandleCallback>) callbacks;
						q.Add(handleCallback.FilterCallback);
					}
					else {
						var q = new ArrayDeque<FilterHandleCallback>(4);
						q.Add((FilterHandleCallback) callbacks);
						q.Add(handleCallback.FilterCallback);
						stmtCallbacks.Put(handle, q);
					}

					continue;
				}

				if (due != null && due.TryGetValue(handle, out var dueCallbacks) && !dueCallbacks.Contains(handleCallback.FilterCallback)) {
					continue;
				}

				var outcome = ProcessSingle(handle, handleCallback, theEvent, version, true);
				if (outcome == FilterMatchOutcome.STALE) {
					staleHandle = handle;
				}
				else if (outcome == FilterMatchOutcome.DELIVERED) {
					delivered.Add(new KeyValuePair<EPStatementAgentInstanceHandle, FilterHandleCallback>(handle, handleCallback.FilterCallback));
				}
			}

			if (stmtCallbacks == null) {
				return staleHandle;
			}

			foreach (var entry in stmtCallbacks) {
				var handle = entry.Key;

				// matches that are processed together are delivered together, so that nothing is due after a delivery
				if (due == null || !due.ContainsKey(handle)) {
					var outcome = ProcessMultiple(handle, entry.Value, theEvent, version, true);
					if (outcome == FilterMatchOutcome.STALE) {
						staleHandle = handle;
					}
					else if (outcome == FilterMatchOutcome.DELIVERED) {
						delivered.Add(new KeyValuePair<EPStatementAgentInstanceHandle, FilterHandleCallback>(handle, null));
					}
				}

				if (_isPrioritized && handle.IsPreemptive) {
					break;
				}
			}

			return staleHandle;
		}

		/// <summary>
		/// Evaluates a stale event again after the lock of an ended partition was released.
		/// </summary>
		private void EvaluateAfterRelease(
			EPStatementAgentInstanceHandle endedHandle,
			EventBean theEvent)
		{
			try {
				EvaluateUntilCurrent(endedHandle, theEvent);
			}
			catch (Exception ex) {
				_services.ExceptionHandlingService.HandleException(ex, endedHandle, ExceptionHandlerExceptionType.PROCESS, theEvent);
			}
		}

		/// <summary>
		/// Dispatch events.
		/// </summary>
		public void Dispatch()
		{
			try {
				_services.DispatchService.Dispatch();
			}
			catch (Exception ex) {
				throw new EPException(ex);
			}
		}

		public bool IsExternalClockingEnabled => _isUsingExternalClocking;

		/// <summary>
		/// Destroy for destroying an runtime instance: sets references to null and clears thread-locals
		/// </summary>
		public void Destroy()
		{
			_services = null;
			RemoveFromThreadLocals();
		}

		public void Initialize()
		{
			InitThreadLocals();
		}

		public void ClearCaches()
		{
			InitThreadLocals();
		}

		public UnmatchedListener UnmatchedListener {
			get => this._unmatchedListener;
			set => this._unmatchedListener = value;
		}

		public long CurrentTime => _services.SchedulingService.Time;

		public string RuntimeURI => _services.RuntimeURI;

		private void RemoveFromThreadLocals()
		{
			_threadLocals?.Remove();
		}

		private void InitThreadLocals()
		{
			RemoveFromThreadLocals();
			_threadLocals = AllocateThreadLocals(
				_services.ThreadLocalManager,
				_isPrioritized,
				_services.RuntimeURI,
				_services.ConfigSnapshot,
				_services.EventBeanService,
				_services.ExceptionHandlingService,
				_services.SchedulingService,
				_services.ImportServiceRuntime.TimeZone,
				_services.ImportServiceRuntime.TimeAbacus,
				_services.VariableManagementService);
		}

		private void ProcessSchedule(long time)
		{
			if (InstrumentationHelper.ENABLED) {
				InstrumentationHelper.Get().QTime(time, _services.RuntimeURI);
			}

			var handles = _threadLocals.GetOrCreate().ScheduleArrayThreadLocal;

			// Evaluation of schedules is protected by an optional scheduling service lock and then the runtime lock
			// We want to stay in this order for allowing the runtime lock as a second-order lock to the
			// services own lock, if it has one.
			using (_services.EventProcessingRWLock.ReadLock.AcquireScope()) {
				_services.SchedulingService.Evaluate(handles);
			}

			try {
				using (_services.EventProcessingRWLock.ReadLock.AcquireScope()) {
					try {
						ProcessScheduleHandles(handles);
					}
					catch (Exception) {
						handles.Clear();
						throw;
					}
				}
			}
			finally {
				if (InstrumentationHelper.ENABLED) {
					InstrumentationHelper.Get().ATime();
				}
			}
		}

		public void ProcessScheduleHandles(ArrayBackedCollection<ScheduleHandle> handles)
		{
			if (ThreadLogUtil.ENABLED_TRACE) {
				ThreadLogUtil.Trace("Found schedules for", handles.Count);
			}

			if (handles.Count == 0) {
				return;
			}

			// handle 1 result separately for performance reasons
			if (handles.Count == 1) {
				var handleArray = handles.Array;
				var handle = (EPStatementHandleCallbackSchedule) handleArray[0];

				if (handle.AgentInstanceHandle.StatementHandle.MetricsHandle.IsEnabled) {
					var metrics = PerformanceMetricsHelper.Call(
						() => ProcessStatementScheduleSingle(handle, _services));

					_services.MetricReportingService.AccountTime(handle.AgentInstanceHandle.StatementHandle.MetricsHandle, metrics, 1);
				}
				else {
					if (_timerThreading) {
						_services.ThreadingService.SubmitTimerWork(new TimerUnitSingle(_services, this, handle));
					}
					else {
						ProcessStatementScheduleSingle(handle, _services);
					}
				}

				handles.Clear();
				return;
			}

			var matchArray = handles.Array;
			var entryCount = handles.Count;

			// sort multiple matches for the event into statements
			var stmtCallbacks = _threadLocals.GetOrCreate().SchedulePerStmtThreadLocal;
			stmtCallbacks.Clear();
			for (var i = 0; i < entryCount; i++) {
				var handleCallback = (EPStatementHandleCallbackSchedule) matchArray[i];
				var handle = handleCallback.AgentInstanceHandle;
				var callback = handleCallback.ScheduleCallback;

				var entry = stmtCallbacks.Get(handle);

				// This statement has not been encountered before
				if (entry == null) {
					stmtCallbacks.Put(handle, callback);
					continue;
				}

				// This statement has been encountered once before
				if (entry is ScheduleHandleCallback) {
					var existingCallback = (ScheduleHandleCallback) entry;
					var entriesX = new ArrayDeque<ScheduleHandleCallback>();
					entriesX.Add(existingCallback);
					entriesX.Add(callback);
					stmtCallbacks.Put(handle, entriesX);
					continue;
				}

				// This statement has been encountered more then once before
				var entries = (ArrayDeque<ScheduleHandleCallback>) entry;
				entries.Add(callback);
			}

			handles.Clear();

			foreach (KeyValuePair<EPStatementAgentInstanceHandle, object> entry in stmtCallbacks) {
				var handle = entry.Key;
				var callbackObject = entry.Value;

				if (handle.StatementHandle.MetricsHandle.IsEnabled) {
					var metrics = PerformanceMetricsHelper.Call(
						() => ProcessStatementScheduleMultiple(handle, callbackObject, _services));

					var numInput = (callbackObject is ICollection<ScheduleHandleCallback> callbackCollection) ? callbackCollection.Count : 1;
					_services.MetricReportingService.AccountTime(handle.StatementHandle.MetricsHandle, metrics, numInput);
				}
				else {
					if (_timerThreading) {
						_services.ThreadingService.SubmitTimerWork(new TimerUnitMultiple(_services, this, handle, callbackObject));
					}
					else {
						ProcessStatementScheduleMultiple(handle, callbackObject, _services);
					}
				}

				if (_isPrioritized && handle.IsPreemptive) {
					break;
				}
			}
		}

		private EventBean WrapEventMap(
			IDictionary<string, object> map,
			string eventTypeName)
		{
			return _services.EventTypeResolvingBeanFactory.AdapterForMap(map, eventTypeName);
		}

		private EventBean WrapEventObjectArray(
			object[] objectArray,
			string eventTypeName)
		{
			return _services.EventTypeResolvingBeanFactory.AdapterForObjectArray(objectArray, eventTypeName);
		}

		private EventBean WrapEventBeanXMLDOM(
			XmlNode node,
			string eventTypeName)
		{
			return _services.EventTypeResolvingBeanFactory.AdapterForXMLDOM(node, eventTypeName);
		}

		private EventBean WrapEventAvro(
			object avroGenericDataDotRecord,
			string eventTypeName)
		{
			return _services.EventTypeResolvingBeanFactory.AdapterForAvro(avroGenericDataDotRecord, eventTypeName);
		}

		private EventBean WrapEventJson(
			string json,
			string eventTypeName)
		{
			return _services.EventTypeResolvingBeanFactory.AdapterForJson(json, eventTypeName);
		}

		public void RouteEventMap(
			IDictionary<string, object> map,
			string eventTypeName)
		{
			if (map == null) {
				throw new ArgumentException("Invalid null event object");
			}

			var theEvent = _services.EventTypeResolvingBeanFactory.AdapterForMap(map, eventTypeName);
			RouteEventInternal(theEvent);
		}

		public void RouteEventBean(
			object @event,
			string eventTypeName)
		{
			if (@event == null) {
				throw new ArgumentException("Invalid null event object");
			}

			var theEvent = _services.EventTypeResolvingBeanFactory.AdapterForBean(@event, eventTypeName);
			RouteEventInternal(theEvent);
		}

		public void RouteEventObjectArray(
			object[] @event,
			string eventTypeName)
		{
			if (@event == null) {
				throw new ArgumentException("Invalid null event object");
			}

			var theEvent = _services.EventTypeResolvingBeanFactory.AdapterForObjectArray(@event, eventTypeName);
			RouteEventInternal(theEvent);
		}

		public void RouteEventXMLDOM(
			XmlNode @event,
			string eventTypeName)
		{
			if (@event == null) {
				throw new ArgumentException("Invalid null event object");
			}

			var theEvent = _services.EventTypeResolvingBeanFactory.AdapterForXMLDOM(@event, eventTypeName);
			RouteEventInternal(theEvent);
		}

		public void RouteEventAvro(
			object avroGenericDataDotRecord,
			string eventTypeName)
		{
			if (avroGenericDataDotRecord == null) {
				throw new ArgumentException("Invalid null event object");
			}

			var theEvent = _services.EventTypeResolvingBeanFactory.AdapterForAvro(avroGenericDataDotRecord, eventTypeName);
			RouteEventInternal(theEvent);
		}

		public void RouteEventJson(
			string json,
			string eventTypeName)
		{
			if (json == null) {
				throw new ArgumentException("Invalid null event object");
			}

			var theEvent = _services.EventTypeResolvingBeanFactory.AdapterForJson(json, eventTypeName);
			RouteEventInternal(theEvent);
		}

		public string URI => RuntimeURI;

		public EventSender GetEventSender(string eventTypeName)
		{
			var eventType = _services.EventTypeRepositoryBus.GetTypeByName(eventTypeName);
			if (eventType == null) {
				throw new EventTypeException("Event type named '" + eventTypeName + "' could not be found");
			}

			// handle built-in types
			var threadingService = _services.ThreadingService;
			if (eventType is BeanEventType) {
				return new EventSenderBean(this, (BeanEventType) eventType, _services.EventBeanTypedEventFactory, threadingService);
			}

			if (eventType is MapEventType) {
				return new EventSenderMap(this, (MapEventType) eventType, _services.EventBeanTypedEventFactory, threadingService);
			}

			if (eventType is ObjectArrayEventType) {
				return new EventSenderObjectArray(this, (ObjectArrayEventType) eventType, _services.EventBeanTypedEventFactory, threadingService);
			}

			if (eventType is BaseXMLEventType) {
				return new EventSenderXMLDOM(this, (BaseXMLEventType) eventType, _services.EventBeanTypedEventFactory, threadingService);
			}

			if (eventType is AvroSchemaEventType) {
				return new EventSenderAvro(this, eventType, _services.EventBeanTypedEventFactory, threadingService);
			}

			if (eventType is JsonEventType) {
				return new EventSenderJsonImpl(this, (JsonEventType) eventType, _services.EventBeanTypedEventFactory, threadingService);
			}

			throw new EventTypeException("An event sender for event type named '" + eventTypeName + "' could not be created as the type is not known");
		}

		public IDictionary<DeploymentIdNamePair, long> StatementNearestSchedules {
			get {
				return GetStatementNearestSchedulesInternal(
					_services.SchedulingServiceSPI,
					_services.StatementLifecycleService);
			}
		}

		public void ClockInternal()
		{
			// Start internal clock which supplies CurrentTimeEvent events every 100ms
			// This may be done without delay thus the write lock indeed must be reentrant.
			if (_services.ConfigSnapshot.Common.TimeSource.TimeUnit != TimeUnit.MILLISECONDS) {
				throw new EPException("Internal timer requires millisecond time resolution");
			}

			_services.TimerService.StartInternalClock();
			_isUsingExternalClocking = false;
		}

		public void ClockExternal()
		{
			// Stop internal clock, for unit testing and for external clocking
			_services.TimerService.StopInternalClock(true);
			_isUsingExternalClocking = true;
		}

		public long NumEventsEvaluated => _services.FilterService.NumEventsEvaluated;

		public void ResetStats()
		{
			_services.FilterService.ResetStats();
			_routedInternal.Set(0);
			_routedExternal.Set(0);
		}

		private static IDictionary<DeploymentIdNamePair, long> GetStatementNearestSchedulesInternal(
			SchedulingServiceSPI schedulingService,
			StatementLifecycleService statementLifecycleSvc)
		{
			var schedulePerStatementId = new Dictionary<int, long>();
			schedulingService.VisitSchedules(
				new ProxyScheduleVisitor() {
					ProcVisit = (visit) => {
						if (schedulePerStatementId.ContainsKey(visit.StatementId)) {
							return;
						}

						schedulePerStatementId.Put(visit.StatementId, visit.Timestamp);
					},
				});

			var result = new Dictionary<DeploymentIdNamePair, long>();
			foreach (var schedule in schedulePerStatementId) {
				var spi = statementLifecycleSvc.GetStatementById(schedule.Key);
				if (spi != null) {
					result.Put(new DeploymentIdNamePair(spi.DeploymentId, spi.Name), schedule.Value);
				}
			}

			return result;
		}

		private void RouteEventInternal(EventBean theEvent)
		{
			var tlEntry = _threadLocals.GetOrCreate();
			if (_internalEventRouter.HasPreprocessing) {
				var exprEvaluatorContext = tlEntry.ExprEvaluatorContext;
				theEvent = _internalEventRouter.Preprocess(theEvent, exprEvaluatorContext, InstrumentationHelper.Get());
				if (theEvent == null) {
					return;
				}
			}

			tlEntry.WorkQueue.Add(theEvent);
		}
	}
} // end of namespace
