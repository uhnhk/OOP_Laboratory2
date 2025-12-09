using System;
using System.Collections.Generic;

namespace OopMonitoringLab
{
    // ==========================
    // 1. МОДЕЛЬ ЗАПРОСА И ОТВЕТА
    // ==========================

    public class Request
    {
        public string ServiceName { get; set; } = string.Empty;
        public int PayloadSize { get; set; }
        public int? DeadlineMs { get; set; }

        public Request(string serviceName, int payloadSize, int? deadlineMs = null)
        {
            ServiceName = serviceName;
            PayloadSize = payloadSize;
            DeadlineMs = deadlineMs;
        }
    }

    public class Response
    {
        public bool IsSuccess { get; set; }
        public int LatencyMs { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }

        public Response(bool isSuccess, int latencyMs, string? errorCode = null, string? errorMessage = null)
        {
            IsSuccess = isSuccess;
            LatencyMs = latencyMs;
            ErrorCode = errorCode;
            ErrorMessage = errorMessage;
        }
    }

    // ======================
    // 2. ИНТЕРФЕЙС СЕРВИСА
    // ======================

    public interface IService
    {
        string Name { get; }
        int BaseLatencyMs { get; }
        double FailureProbability { get; }

        Response Process(Request request);
    }

    // =======================
    // 3. БАЗОВЫЙ КЛАСС СЕРВИСА
    // =======================

    public abstract class ServiceBase : IService
    {
        private readonly Random _random = new Random();

        public string Name { get; protected set; }
        public int BaseLatencyMs { get; protected set; }
        public double FailureProbability { get; protected set; }

        protected ServiceBase(string name, int baseLatencyMs, double failureProbability)
        {
            Name = name;
            BaseLatencyMs = baseLatencyMs;
            FailureProbability = failureProbability;
        }

        public abstract Response Process(Request request);

        protected int GenerateLatency()
        {
            int delta = (int)(BaseLatencyMs * 0.5);
            int jitter = _random.Next(-delta, delta + 1);
            int latency = BaseLatencyMs + jitter;
            return Math.Max(latency, 0);
        }

        protected bool ShouldFail()
        {
            return _random.NextDouble() < FailureProbability;
        }

        protected virtual void Log(Request request, Response response)
        {
            Console.WriteLine($"[{Name}] payload={request.PayloadSize}, " +
                              $"success={response.IsSuccess}, latency={response.LatencyMs} ms, " +
                              $"errorCode={response.ErrorCode}");
        }
    }

    public class FastService : ServiceBase
    {
        public FastService()
            : base("FastService", baseLatencyMs: 50, failureProbability: 0.05)
        {
        }

        public override Response Process(Request request)
        {
            try
            {
                int latency = GenerateLatency();
                bool fail = ShouldFail();

                Response response;
                if (fail)
                {
                    response = new Response(false, latency, "FAST_ERROR", "Fast service simulated error.");
                }
                else
                {
                    response = new Response(true, latency);
                }

                Log(request, response);
                return response;
            }
            catch (Exception ex)
            {
                var response = new Response(false, 0, "EXCEPTION", ex.Message);
                Log(request, response);
                return response;
            }
        }
    }
    public class SlowService : ServiceBase
    {
        public SlowService()
            : base("SlowService", baseLatencyMs: 200, failureProbability: 0.15)
        {
        }

        public override Response Process(Request request)
        {
            try
            {
                int latency = GenerateLatency();
                bool fail = ShouldFail();

                Response response;
                if (fail)
                {
                    response = new Response(false, latency, "SLOW_ERROR", "Slow service simulated error.");
                }
                else
                {
                    response = new Response(true, latency);
                }

                Log(request, response);
                return response;
            }
            catch (Exception ex)
            {
                var response = new Response(false, 0, "EXCEPTION", ex.Message);
                Log(request, response);
                return response;
            }
        }
    }



    // ==============================
    // 4. МЕТРИКИ И СБОР НАБЛЮДАЕМОСТИ
    // ==============================

    public class ServiceMetrics
    {
        public string ServiceName { get; }
        public int RateLimitedRequests { get; private set; }

        public int TotalRequests { get; private set; }
        public int SuccessfulRequests { get; private set; }
        public int FailedRequests { get; private set; }

        public double AverageLatencyMs { get; private set; }
        public int MaxLatencyMs { get; private set; }

        public ServiceMetrics(string serviceName)
        {
            ServiceName = serviceName;
        }

        public double ErrorRate =>
            TotalRequests == 0 ? 0.0 : (double)FailedRequests / TotalRequests;

        public void Update(Response response)
        {
            TotalRequests++;

            if (response.IsSuccess)
            {
                SuccessfulRequests++;
            }
            else
            {
                FailedRequests++;

                if (response.ErrorCode == "RATE_LIMITED")
                {
                    RateLimitedRequests++;
                }
            }

            AverageLatencyMs =
                ((AverageLatencyMs * (TotalRequests - 1)) + response.LatencyMs) / TotalRequests;

            if (response.LatencyMs > MaxLatencyMs)
                MaxLatencyMs = response.LatencyMs;
        }

    }


    public interface IMetricsCollector
    {
        void RegisterService(IService service);
        void Record(Request request, Response response);
        IReadOnlyCollection<ServiceMetrics> GetCurrentMetrics();
    }

    public class InMemoryMetricsCollector : IMetricsCollector
    {
        private readonly Dictionary<string, ServiceMetrics> _metricsByService =
            new Dictionary<string, ServiceMetrics>();

        public void RegisterService(IService service)
        {
            if (!_metricsByService.ContainsKey(service.Name))
            {
                _metricsByService[service.Name] = new ServiceMetrics(service.Name);
            }
        }

        public void Record(Request request, Response response)
        {
            if (!_metricsByService.TryGetValue(request.ServiceName, out var metrics))
            {
                metrics = new ServiceMetrics(request.ServiceName);
                _metricsByService[request.ServiceName] = metrics;
            }

            metrics.Update(response);
        }

        public IReadOnlyCollection<ServiceMetrics> GetCurrentMetrics()
        {
            return _metricsByService.Values;
        }
    }

    // ============================
    // 4.1. ОГРАНИЧИТЕЛЬ СКОРОСТИ (RATE LIMITER)
    // ============================

    public interface IRateLimiter
    {
        bool TryAcquire(string serviceName, int currentTimeUnit);
    }

    public class FixedWindowRateLimiter : IRateLimiter
    {
        private class WindowState
        {
            public int WindowId { get; set; }
            public int Count { get; set; }
        }

        private readonly int _maxRequestsPerWindow;
        private readonly int _windowSize;
        private readonly Dictionary<string, WindowState> _states = new Dictionary<string, WindowState>();

        public FixedWindowRateLimiter(int maxRequestsPerWindow, int windowSize)
        {
            _maxRequestsPerWindow = maxRequestsPerWindow;
            _windowSize = windowSize;
        }

        public bool TryAcquire(string serviceName, int currentTimeUnit)
        {
            int windowId = currentTimeUnit / _windowSize;

            if (!_states.TryGetValue(serviceName, out var state))
            {
                state = new WindowState { WindowId = windowId, Count = 0 };
                _states[serviceName] = state;
            }

            if (state.WindowId != windowId)
            {
                state.WindowId = windowId;
                state.Count = 0;
            }

            if (state.Count >= _maxRequestsPerWindow)
            {
                return false; 
            }

            state.Count++;
            return true;
        }
    }

    // ============================
    // 5. ОЦЕНКА "ЗДОРОВЬЯ" СЕРВИСА
    // ============================

    public enum ServiceHealth
    {
        Healthy,
        Degraded,
        Unhealthy
    }

    public class ServiceHealthEvaluator
    {
        public double MaxHealthyErrorRate { get; set; } = 0.05;
        public double MaxDegradedErrorRate { get; set; } = 0.20;
        public int MaxHealthyLatencyMs { get; set; } = 150;
        public int MaxDegradedLatencyMs { get; set; } = 400;

        public ServiceHealth Evaluate(ServiceMetrics metrics)
        {
            double errorRate = metrics.ErrorRate;
            double avgLatency = metrics.AverageLatencyMs;

            if (errorRate <= MaxHealthyErrorRate && avgLatency <= MaxHealthyLatencyMs)
            {
                return ServiceHealth.Healthy;
            }

            if (errorRate <= MaxDegradedErrorRate && avgLatency <= MaxDegradedLatencyMs)
            {
                return ServiceHealth.Degraded;
            }

            return ServiceHealth.Unhealthy;
        }
    }


    // ======================
    // 6. ГЛАВНЫЙ МОДУЛЬ (Main)
    // ======================

    public class Program
    {
        public static void Main(string[] args)
        {
            IService fastService = new FastService();
            IService slowService = new SlowService();

            IMetricsCollector metricsCollector = new InMemoryMetricsCollector();
            metricsCollector.RegisterService(fastService);
            metricsCollector.RegisterService(slowService);

            ServiceHealthEvaluator healthEvaluator = new ServiceHealthEvaluator();

            var random = new Random();
            List<Request> requests = new List<Request>();

            IRateLimiter rateLimiter = new FixedWindowRateLimiter(
                maxRequestsPerWindow: 10,   
                windowSize: 10              
            );

            for (int i = 0; i < 100; i++)
            {
                string targetService = random.Next(2) == 0 ? fastService.Name : slowService.Name;
                int payload = random.Next(10, 1000);     
                int? deadline = random.Next(2) == 0 ? null : random.Next(100, 1000); 

                requests.Add(new Request(targetService, payload, deadline));
            }

            int counter = 0;

            foreach (var request in requests)
            {
                IService service = request.ServiceName == fastService.Name
                    ? fastService
                    : slowService;

                int currentTimeUnit = counter; 

                Response response;

                if (rateLimiter.TryAcquire(service.Name, currentTimeUnit))
                {
                    response = service.Process(request);
                }
                else
                {
                    response = new Response(
                        isSuccess: false,
                        latencyMs: 0,
                        errorCode: "RATE_LIMITED",
                        errorMessage: "Request rejected by rate limiter.");
                }

                metricsCollector.Record(request, response);


                counter++;

                if (counter % 10 == 0)
                {
                    Console.WriteLine();
                    Console.WriteLine("==== METRICS AFTER " + counter + " REQUESTS ====");

                    foreach (var m in metricsCollector.GetCurrentMetrics())
                    {
                        var health = healthEvaluator.Evaluate(m);
                        Console.WriteLine(
                        $"Service={m.ServiceName}, " +
                        $"Total={m.TotalRequests}, Success={m.SuccessfulRequests}, Fail={m.FailedRequests}, " +
                        $"RateLimited={m.RateLimitedRequests}, " +
                        $"AvgLatency={m.AverageLatencyMs:F1} ms, MaxLatency={m.MaxLatencyMs} ms, " +
                        $"ErrorRate={m.ErrorRate:P1}, Health={health}");

                    }
                }
            }

            Console.WriteLine();
            Console.WriteLine("==== FINAL METRICS ====");
            foreach (var m in metricsCollector.GetCurrentMetrics())
            {
                var health = healthEvaluator.Evaluate(m);
                Console.WriteLine(
                $"Service={m.ServiceName}, " +
                $"Total={m.TotalRequests}, Success={m.SuccessfulRequests}, Fail={m.FailedRequests}, " +
                $"RateLimited={m.RateLimitedRequests}, " +
                $"AvgLatency={m.AverageLatencyMs:F1} ms, MaxLatency={m.MaxLatencyMs} ms, " +
                $"ErrorRate={m.ErrorRate:P1}, Health={health}");

            }

            Console.WriteLine("Press any key to exit...");
            Console.ReadKey();
        }
    }
}
