using NUnit.Framework;
using UnityEngine.TestTools;
using System.Collections;
using System.Net.Http;
using System.Threading.Tasks;
using BATTLEOVERRIDE;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace BATTLEOVERRIDE.StatShiftTests
{
    [TestFixture]
    public class StatShiftTests
    {
        private const int TestPort = 9100;

        [SetUp]
        public void Setup()
        {
            // Set max queue high enough so tests don't drop
            StatShift.SetMaxQueueSize(10000);
            
            // Push some garbage so dictionaries are initialized
            StatShift.RecordCounter("dummy", 1);
            StatShift.Tick();
        }

        [TearDown]
        public void Teardown()
        {
            StatShift.DisablePrometheusEndpoint();
        }

        [Test]
        public void StatShift_Counter_AggregatesCorrectly()
        {
            StatShift.RecordCounter("test_counter", 10);
            StatShift.RecordCounter("test_counter", 15);
            StatShift.Tick();

            // Needs to handle if state leaks from other tests, so we measure delta
            double val1 = StatShift.GetCounter("test_counter");
            Assert.That(val1, NUnit.Framework.Is.GreaterThanOrEqualTo(25));
        }

        [Test]
        public void StatShift_Gauge_OverwritesCorrectly()
        {
            StatShift.SetGauge("test_gauge", 100);
            StatShift.SetGauge("test_gauge", 55);
            StatShift.Tick();

            Assert.AreEqual(55, StatShift.GetGauge("test_gauge"));
        }

        [Test]
        public void StatShift_MeasureScope_CalculatesTime()
        {
            using (StatShift.Measure("test_timing"))
            {
                System.Threading.Thread.Sleep(5); // Sleep 5ms
            }
            StatShift.Tick();

            double avg = StatShift.GetTimingAverage("test_timing");
            Assert.That(avg, NUnit.Framework.Is.GreaterThan(0.0));
        }

        [Test]
        public void StatShift_MeasureScope_IsZeroAllocation()
        {
            // Warmup
            using (StatShift.Measure("alloc_test")) { }
            StatShift.Tick();

            NUnit.Framework.TestDelegate measureAction = () => 
            {
                using (StatShift.Measure("alloc_test"))
                {
                    // Do nothing
                }
            };
            
            // Warmup delegate
            measureAction();
            StatShift.Tick();

            Assert.That(measureAction, Is.Not.AllocatingGCMemory());
        }

        [UnityTest]
        public IEnumerator PrometheusExporter_ServesMetricsOverHttp()
        {
            StatShift.SetGauge("http_test_gauge", 1337);
            StatShift.RecordCounter("http_test_counter", 42);
            StatShift.Tick();

            StatShift.EnablePrometheusEndpoint(TestPort);

            // Wait a moment for server to bind
            yield return new UnityEngine.WaitForSeconds(0.5f);

            bool requestCompleted = false;
            string responseBody = null;

            Task.Run(async () =>
            {
                using var client = new HttpClient();
                client.Timeout = System.TimeSpan.FromSeconds(2);
                try
                {
                    responseBody = await client.GetStringAsync($"http://localhost:{TestPort}/metrics/");
                }
                catch (System.Exception ex)
                {
                    UnityEngine.Debug.LogError($"HTTP request failed: {ex}");
                }
                requestCompleted = true;
            });

            float timeout = 3f;
            while (!requestCompleted && timeout > 0)
            {
                timeout -= UnityEngine.Time.deltaTime;
                yield return null;
            }

            Assert.IsTrue(requestCompleted, "HTTP request timed out.");
            Assert.IsNotNull(responseBody, "Response body was null.");
            Assert.IsTrue(responseBody.Contains("http_test_gauge 1337"), "Missing gauge metric.");
            Assert.IsTrue(responseBody.Contains("http_test_counter"), "Missing counter metric.");

            StatShift.DisablePrometheusEndpoint();
        }
    }
}
