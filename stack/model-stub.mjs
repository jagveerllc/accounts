// An OpenAI-compatible model for the hosted stack in compose (stack/compose.saas.yaml): no dependencies, never
// shipped. It answers Chat Completions with deterministic text and token counts, so the apps' AI
// features run and report real `usage` numbers to the control plane without a live model. Arxtic isn't served
// here: its live sections and assistant need answers built from their prompts, which its own stub model gives
// (arxtic-model in the stack, test/stub-model/server.mjs in Arxtic's checkout).
//
//   POST /v1/chat/completions   by `model`:
//     e2e-biostox  a Biostox Ask step: the final answer, without citations
//                  ({kind: answer, answer, citations: []});       usage  900 + 350 = 1250 tokens
//     e2e-chaox    Chaox's AI agent: when the request offers the tool propose_code, a short text and one
//                  propose_code call with a counter simulation (Chaox's Python), which ends the turn; once a tool
//                  result is in the conversation (Chaox refused the code), a text answer, so a turn never loops.
//                  Without that tool, the text and the counter in a python block.  usage 1600 + 400 = 2000 tokens
//     other        the Biostox step;                              usage 1000 + 250 = 1250 tokens
//     With "stream": true (Chaox's agent) the answer comes as server-sent chunks, the tool call in one delta, and
//     the usage in a last chunk without choices, as OpenAI does with stream_options.include_usage. As Chaox's own
//     stub (test/e2e/stub-control-plane.mjs in its checkout) answers.
//   GET  /v1/models             the models above
//   GET  /_calls                every completion so far: {model, at, promptChars}
//   GET  /health                200
//
// Environment: PORT (8080).
import http from 'node:http';

const port = Number(process.env.PORT ?? 8080);
const calls = [];

// Chaox's simulation API (import chaox as cx): Chaox checks it in the cloudrunner before handing it over.
const SIMULATION = [
  'import chaox as cx',
  '',
  'cx.settings(steps=100, dt=0.1)',
  '',
  'def setup(sim):',
  '    sim.counter = 0',
  '',
  'def step(sim, dt):',
  '    sim.counter += 1',
  '    cx.metric("counter", sim.counter)',
].join('\n');
const answers = {
  'e2e-biostox': {
    content: { kind: 'answer', answer: 'Answered by the end-to-end stub model.', citations: [] },
    usage: { prompt_tokens: 900, completion_tokens: 350 },
  },
  'e2e-chaox': {
    text: `Here is a counter simulation.\n\n\`\`\`python\n${SIMULATION}\n\`\`\`\n`,
    // The agent's answer: propose_code with the whole sim.py.
    agent: {
      text: 'Here is a counter simulation.',
      call: { name: 'propose_code', arguments: { code: SIMULATION, explanation: 'A counter that counts every step.' } },
      // After a tool result (the code was refused): plain text, which ends the turn.
      after: 'The end-to-end stub model has nothing more to offer.',
    },
    usage: { prompt_tokens: 1600, completion_tokens: 400 },
  },
};
const fallback = {
  content: {
    kind: 'answer',
    answer: 'Answered by the end-to-end stub model.',
    citations: [],
  },
  usage: { prompt_tokens: 1000, completion_tokens: 250 },
};

const send = (res, status, body) => {
  res.writeHead(status, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify(body));
};

http
  .createServer((req, res) => {
    let data = '';
    req.on('data', (chunk) => (data += chunk));
    req.on('end', () => {
      const path = new URL(req.url, 'http://model').pathname;
      if (path === '/health') return send(res, 200, { ok: true });
      if (path === '/_calls') return send(res, 200, calls);
      if (path === '/v1/models') {
        return send(res, 200, { object: 'list', data: Object.keys(answers).map((id) => ({ id, object: 'model', owned_by: 'e2e' })) });
      }
      if (path !== '/v1/chat/completions' || req.method !== 'POST') return send(res, 404, { error: { message: 'Not found' } });

      let body = {};
      try {
        body = JSON.parse(data || '{}');
      } catch {
        return send(res, 400, { error: { message: 'The body is not JSON' } });
      }
      const answer = answers[body.model] ?? fallback;
      const messages = Array.isArray(body.messages) ? body.messages : [];
      const promptChars = messages.reduce((n, m) => n + String(m.content ?? '').length, 0);
      calls.push({ model: body.model ?? null, at: new Date().toISOString(), promptChars });
      const usage = { ...answer.usage, total_tokens: answer.usage.prompt_tokens + answer.usage.completion_tokens };
      // Chaox's agent: one propose_code call while the conversation has no tool result yet, then text.
      const offered = !!answer.agent && Array.isArray(body.tools) && body.tools.some((t) => t?.function?.name === answer.agent.call.name);
      const call = offered && !messages.some((m) => m?.role === 'tool') ? answer.agent.call : null;
      const text = offered ? (call ? answer.agent.text : answer.agent.after) : answer.text ?? JSON.stringify(answer.content);
      const toolCall = call && {
        id: `call_e2e_${calls.length}`,
        type: 'function',
        function: { name: call.name, arguments: JSON.stringify(call.arguments) },
      };
      const finish = call ? 'tool_calls' : 'stop';
      if (body.stream) {
        res.writeHead(200, { 'Content-Type': 'text/event-stream' });
        const chunk = (value) => res.write(`data: ${JSON.stringify({ id: `chatcmpl-e2e-${calls.length}`, object: 'chat.completion.chunk', ...value })}\n\n`);
        for (const part of text.match(/[\s\S]{1,40}/g)) chunk({ choices: [{ index: 0, delta: { content: part }, finish_reason: null }] });
        if (toolCall) chunk({ choices: [{ index: 0, delta: { tool_calls: [{ index: 0, ...toolCall }] }, finish_reason: null }] });
        chunk({ choices: [{ index: 0, delta: {}, finish_reason: finish }] });
        chunk({ choices: [], usage });
        return res.end('data: [DONE]\n\n');
      }
      return send(res, 200, {
        id: `chatcmpl-e2e-${calls.length}`,
        object: 'chat.completion',
        created: Math.floor(Date.now() / 1000),
        model: body.model ?? 'e2e',
        choices: [{
          index: 0,
          message: { role: 'assistant', content: text, ...(toolCall ? { tool_calls: [toolCall] } : {}) },
          finish_reason: finish,
        }],
        usage,
      });
    });
  })
  .listen(port, () => console.log(`stub model on :${port}`));
