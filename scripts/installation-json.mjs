import { readFileSync } from 'node:fs';

// JSON.parse alone silently drops earlier members with the same key. Reject
// both literal duplicates and escaped spellings of the same instance ID.
export function parseDocument(text) {
  const result = JSON.parse(text);
  const objects = [];
  for (const [token, separator] of text.matchAll(/"(?:[^"\\]|\\.)*"(\s*:)?|[{}]/g)) {
    if (token === '{') objects.push(new Set());
    else if (token === '}') objects.pop();
    else if (separator) {
      const key = JSON.parse(token.slice(0, -separator.length));
      const names = objects.at(-1);
      if (names.has(key)) throw new Error('Duplicate field in JSON document');
      names.add(key);
    }
  }
  return result;
}
export const read = path => parseDocument(readFileSync(path, 'utf8'));
