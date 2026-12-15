import http from 'k6/http';
import { check, sleep } from 'k6';
import { Rate, Trend } from 'k6/metrics';

const apiUrl = __ENV.API_URL || 'http://api:8080';
const adminKey = __ENV.ADMIN_KEY || 'hookrelay-dev-admin-key';
const targetUrl = __ENV.TARGET_URL || 'http://sample-receiver:8080/webhook';
const endpointCount = parseInt(__ENV.ENDPOINT_COUNT || '8', 10);
const endpointMaxConcurrency = parseInt(__ENV.ENDPOINT_MAX_CONCURRENCY || '8', 10);
const targetRps = parseInt(__ENV.TARGET_RPS || '320', 10);
const duration = __ENV.DURATION || '30s';
const probeRps = parseInt(__ENV.PROBE_RPS || '2', 10);
const probeTimeoutMs = parseInt(__ENV.PROBE_TIMEOUT_MS || '15000', 10);
const preAllocatedVUs = parseInt(__ENV.PRE_ALLOCATED_VUS || '40', 10);
const maxVUs = parseInt(__ENV.MAX_VUS || '160', 10);
const minIngestRps = Math.floor(targetRps * 0.95);
const maxDroppedRate = Math.max(1, targetRps * 0.05);

const e2eObservedMs = new Trend('hookrelay_e2e_observed_ms', true);
const firstAttemptLatencyMs = new Trend('hookrelay_first_attempt_latency_ms', true);
const probeSucceeded = new Rate('hookrelay_probe_succeeded');

export const options = {
  scenarios: {
    ingest_load: {
      executor: 'constant-arrival-rate',
      exec: 'sendEvent',
      rate: targetRps,
      timeUnit: '1s',
      duration,
      preAllocatedVUs,
      maxVUs,
    },
    latency_probe: {
      executor: 'constant-arrival-rate',
      exec: 'probeLatency',
      rate: probeRps,
      timeUnit: '1s',
      duration,
      preAllocatedVUs: 8,
      maxVUs: 32,
    },
  },
  thresholds: {
    'http_req_failed{scenario:ingest_load}': ['rate<0.01'],
    'iterations{scenario:ingest_load}': [`rate>=${minIngestRps}`],
    'dropped_iterations{scenario:ingest_load}': [`rate<${maxDroppedRate}`],
    hookrelay_probe_succeeded: ['rate==1'],
    hookrelay_first_attempt_latency_ms: ['p(99)<2000'],
  },
};

export function setup() {
  const tenantRes = http.post(
    `${apiUrl}/admin/tenants`,
    JSON.stringify({ name: `k6-e2e-${Date.now()}` }),
    {
      headers: {
        'Content-Type': 'application/json',
        'X-Admin-Key': adminKey,
      },
    }
  );

  check(tenantRes, { 'tenant created (201)': (r) => r.status === 201 });
  if (tenantRes.status !== 201) {
    throw new Error(`Failed to create tenant: status=${tenantRes.status}`);
  }

  const tenant = tenantRes.json();
  const apiKey = tenant.apiKey.secret;

  for (let i = 0; i < endpointCount; i++) {
    const epRes = http.post(
      `${apiUrl}/v1/endpoints`,
      JSON.stringify({
        url: targetUrl,
        description: `k6 e2e shard ${i}`,
        eventTypes: [`e2e.shard.${i}`],
        maxConcurrency: endpointMaxConcurrency,
      }),
      {
        headers: {
          'Content-Type': 'application/json',
          Authorization: `Bearer ${apiKey}`,
        },
      }
    );

    check(epRes, { 'endpoint created (201)': (r) => r.status === 201 });
    if (epRes.status !== 201) {
      throw new Error(`Failed to create endpoint shard ${i}: status=${epRes.status}`);
    }
  }

  console.log(`LOADTEST_TENANT_ID=${tenant.id}`);
  console.log(`LOADTEST_ENDPOINTS=${endpointCount}`);

  return {
    tenantId: tenant.id,
    apiKey,
    endpointCount,
  };
}

export function sendEvent(data) {
  const shard = (__VU + __ITER) % data.endpointCount;
  const payload = JSON.stringify({
    eventType: `e2e.shard.${shard}`,
    payload: {
      orderId: `${__VU}-${__ITER}`,
      shard,
      amount: 99.9,
    },
  });

  const res = http.post(`${apiUrl}/v1/events`, payload, {
    headers: {
      'Content-Type': 'application/json',
      Authorization: `Bearer ${data.apiKey}`,
    },
    tags: { name: 'POST /v1/events (e2e)' },
  });

  check(res, {
    'ingest status is 202': (r) => r.status === 202,
  });
}

export function probeLatency(data) {
  const startedMs = Date.now();
  const headers = {
    'Content-Type': 'application/json',
    Authorization: `Bearer ${data.apiKey}`,
  };

  const ingestRes = http.post(
    `${apiUrl}/v1/events`,
    JSON.stringify({
      eventType: 'e2e.shard.0',
      payload: {
        probe: true,
        vu: __VU,
        iter: __ITER,
      },
    }),
    {
      headers,
      tags: { name: 'POST /v1/events (probe)' },
    }
  );

  if (ingestRes.status !== 202) {
    probeSucceeded.add(false);
    return;
  }

  const eventId = ingestRes.json('eventId');
  if (!eventId) {
    probeSucceeded.add(false);
    return;
  }

  const deadline = startedMs + probeTimeoutMs;
  let deliveryId = null;

  while (Date.now() < deadline) {
    const listRes = http.get(`${apiUrl}/v1/deliveries?eventId=${eventId}&limit=5`, {
      headers: { Authorization: `Bearer ${data.apiKey}` },
      tags: { name: 'GET /v1/deliveries?eventId' },
    });

    if (listRes.status === 200) {
      const items = listRes.json('items');
      if (Array.isArray(items) && items.length > 0 && items[0].status === 'succeeded') {
        deliveryId = items[0].id;
        break;
      }
    }

    sleep(0.05);
  }

  if (!deliveryId) {
    probeSucceeded.add(false);
    return;
  }

  e2eObservedMs.add(Date.now() - startedMs);

  const detailsRes = http.get(`${apiUrl}/v1/deliveries/${deliveryId}`, {
    headers: { Authorization: `Bearer ${data.apiKey}` },
    tags: { name: 'GET /v1/deliveries/{id}' },
  });

  if (detailsRes.status === 200) {
    const details = detailsRes.json();
    if (details && Array.isArray(details.attempts) && details.attempts.length > 0) {
      const createdAtMs = Date.parse(details.createdAt);
      const firstAttemptStartedMs = Date.parse(details.attempts[0].startedAt);
      if (!Number.isNaN(createdAtMs) && !Number.isNaN(firstAttemptStartedMs)) {
        firstAttemptLatencyMs.add(Math.max(0, firstAttemptStartedMs - createdAtMs));
        probeSucceeded.add(true);
        return;
      }
    }
  }

  probeSucceeded.add(false);
}

