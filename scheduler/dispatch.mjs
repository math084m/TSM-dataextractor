const workflow = "https://api.github.com/repos/math084m/TSM-dataextractor/actions/workflows/import-prices.yml/dispatches";

async function dispatchPrices(env) {
  if (!env.GITHUB_DISPATCH_TOKEN) {
    throw new Error("GITHUB_DISPATCH_TOKEN is not configured");
  }

  const response = await fetch(workflow, {
    method: "POST",
    redirect: "manual",
    headers: {
      Accept: "application/vnd.github+json",
      Authorization: `Bearer ${env.GITHUB_DISPATCH_TOKEN}`,
      "Content-Type": "application/json",
      "User-Agent": "tsm-price-scheduler",
      "X-GitHub-Api-Version": "2026-03-10",
    },
    body: JSON.stringify({ ref: "main" }),
  });

  if (!response.ok) {
    const requestId = response.headers.get("x-github-request-id") ?? "unavailable";
    throw new Error(`GitHub dispatch failed (HTTP ${response.status}, request ID ${requestId})`);
  }

  const { workflow_run_id } = await response.json();
  console.log(`Dispatched TSM price import run ${workflow_run_id}`);
}

export default {
  async scheduled(_controller, env) {
    await dispatchPrices(env);
  },

  async queue(batch, env) {
    for (const message of batch.messages) {
      if (message.body?.action !== "import-prices") {
        console.error("Ignoring unsupported queue message");
        message.ack();
        continue;
      }

      await dispatchPrices(env);
      message.ack();
    }
  },
};
