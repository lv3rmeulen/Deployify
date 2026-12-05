'use strict';
const test = require('node:test');
const assert = require('node:assert');
const { render, marker } = require('./preview-comment.js');

const state = (over = {}) => ({
  mode: 'preview', environment: 'pr-42', url: 'https://api-pr-42.up.railway.app', exitCode: '0',
  sha: '0123456789abcdef', runUrl: 'https://github.com/o/r/actions/runs/1', projectPath: 'src/AppHost', ...over,
});

test('starts with the marker for the project', () => {
  assert.ok(render(state()).startsWith(marker('src/AppHost')));
  assert.notStrictEqual(marker('a'), marker('b'));
});

test('links the preview', () => {
  const body = render(state());
  assert.match(body, /### Deployify preview · `pr-42`/);
  assert.match(body, /`0123456` is live at https:\/\/api-pr-42\.up\.railway\.app/);
});

test('without a public address', () => {
  assert.match(render(state({ url: '' })), /Deployed `0123456`\./);
});

test('a failed deploy', () => {
  assert.match(render(state({ exitCode: '1' })), /Deploying `0123456` failed \(exit code 1\)/);
});

test('cleanup', () => {
  assert.match(render(state({ mode: 'preview-cleanup' })), /Removed `pr-42` and its data/);
});
