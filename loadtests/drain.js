import http from 'k6/http';
import { check } from 'k6';

const apiUrl = __ENV.API_URL || 'http://api:8080';
const adminKey = __ENV.ADMIN_KEY || 'hookrelay-dev-admin-key';
const targetUrl = __ENV.TARGET_URL || 'http://sample-receiver:8080/webhook';
const endpointCount = parseInt(__ENV.ENDPOINT_COUNT || '8', 10);
const endpointMaxConcurrency = parseInt(__ENV.ENDPOINT_MAX_CONCURRENCY || '8', 10);
const totalEvents = parseInt(__ENV.TOTAL_EVENTS || '4000', 10);
const vus = parseInt(__ENV.VUS || '40', 10);

export const options = {
  scenarios: {
    drain_seed: {
      executor: 'shared-iterations',
      vus,
      iterations: totalEvents,
      maxDuration: '120s',
    },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
  },
};

export function setup() {
  const tenantRes = http.post(
    `${apiUrl}/admin/tenants`,
    JSON.stringify({ name: `k6-drain-${Date.now()}` }),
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
        description: `k6 drain shard ${i}`,
        eventTypes: [`drain.shard.${i}`],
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

export default function (data) {
  const shard = (__VU + __ITER) % data.endpointCount;
  const payload = JSON.stringify({
    eventType: `drain.shard.${shard}`,
    payload: {
      seq: __ITER,
      shard,
      vu: __VU,
    },
  });

  const res = http.post(`${apiUrl}/v1/events`, payload, {
    headers: {
      'Content-Type': 'application/json',
      Authorization: `Bearer ${data.apiKey}`,
    },
    tags: { name: 'POST /v1/events (drain)' },
  });

  check(res, {
    'ingest status is 202': (r) => r.status === 202,
  });
}

