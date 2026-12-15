import http from 'k6/http';
import { check } from 'k6';

const apiUrl = __ENV.API_URL || 'http://api:8080';
const adminKey = __ENV.ADMIN_KEY || 'hookrelay-dev-admin-key';
const targetUrl = __ENV.TARGET_URL || 'http://sample-receiver:8080/webhook';
const endpointCount = parseInt(__ENV.ENDPOINT_COUNT || '1', 10);
const endpointMaxConcurrency = parseInt(__ENV.ENDPOINT_MAX_CONCURRENCY || '8', 10);
const targetRps = parseInt(__ENV.TARGET_RPS || '500', 10);
const duration = __ENV.DURATION || '30s';
const preAllocatedVUs = parseInt(__ENV.PRE_ALLOCATED_VUS || '50', 10);
const maxVUs = parseInt(__ENV.MAX_VUS || '200', 10);
const minIngestRps = Math.floor(targetRps * 0.95);
const maxDroppedRate = Math.max(1, targetRps * 0.05);

export const options = {
  scenarios: {
    ingest_load: {
      executor: 'constant-arrival-rate',
      rate: targetRps,
      timeUnit: '1s',
      duration,
      preAllocatedVUs,
      maxVUs,
    },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    http_req_duration: ['p(99)<100'],
    iterations: [`rate>=${minIngestRps}`],
    dropped_iterations: [`rate<${maxDroppedRate}`],
  },
};

export function setup() {
  const tenantRes = http.post(
    `${apiUrl}/admin/tenants`,
    JSON.stringify({ name: `k6-ingest-${Date.now()}` }),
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
        description: `k6 ingest endpoint ${i}`,
        eventTypes: ['loadtest.*'],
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
      throw new Error(`Failed to create endpoint ${i}: status=${epRes.status}`);
    }
  }

  console.log(`LOADTEST_TENANT_ID=${tenant.id}`);
  console.log(`LOADTEST_ENDPOINTS=${endpointCount}`);

  return {
    tenantId: tenant.id,
    apiKey,
  };
}

export default function (data) {
  const payload = JSON.stringify({
    eventType: 'loadtest.order.created',
    payload: {
      orderId: `${__VU}-${__ITER}`,
      vu: __VU,
      iter: __ITER,
      amount: 42.5,
      currency: 'USD',
    },
  });

  const res = http.post(`${apiUrl}/v1/events`, payload, {
    headers: {
      'Content-Type': 'application/json',
      Authorization: `Bearer ${data.apiKey}`,
    },
    tags: { name: 'POST /v1/events' },
  });

  check(res, {
    'status is 202': (r) => r.status === 202,
  });
}

