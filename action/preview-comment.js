// Keeps one pull request comment saying where the PR's preview environment is, or that it was
// removed. Runs inside actions/github-script; `render` is pure so the tests can call it directly.
'use strict';

function marker(projectPath) {
  return `<!-- deployify-preview project=${projectPath || '.'} -->`;
}

function code(text) {
  return '`' + String(text).replace(/`/g, "'") + '`';
}

/**
 * @param {object} state { mode, environment, url, exitCode, sha, runUrl, projectPath }
 */
function render(state) {
  const lines = [marker(state.projectPath), `### Deployify preview · ${code(state.environment)}`, ''];
  const sha = state.sha ? code(state.sha.slice(0, 7)) : 'this commit';
  if (state.mode === 'preview-cleanup') {
    lines.push(`🧹 Removed ${code(state.environment)} and its data when the pull request closed.`);
  } else if (String(state.exitCode) !== '0') {
    lines.push(`❌ Deploying ${sha} failed (exit code ${state.exitCode}).`);
  } else if (state.url) {
    lines.push(`🚀 ${sha} is live at ${state.url}`);
  } else {
    lines.push(`🚀 Deployed ${sha}.`);
  }

  if (state.runUrl) {
    lines.push('', `<sub>[Run](${state.runUrl})</sub>`);
  }

  return lines.join('\n');
}

async function run({ github, context, core }) {
  const env = process.env;
  const state = {
    mode: env.MODE,
    environment: env.PREVIEW_ENV_NAME,
    url: env.PREVIEW_URL,
    exitCode: env.PREVIEW_EXIT_CODE || '0',
    projectPath: env.PROJECT_PATH,
    sha: (context.payload.pull_request && context.payload.pull_request.head.sha) || context.sha,
    runUrl: `${context.serverUrl}/${context.repo.owner}/${context.repo.repo}/actions/runs/${context.runId}`,
  };
  if (!context.issue.number) return;

  const body = render(state);
  const { owner, repo } = context.repo;
  const issue_number = context.issue.number;
  const mark = marker(state.projectPath);
  try {
    const comments = await github.paginate(github.rest.issues.listComments, { owner, repo, issue_number, per_page: 100 });
    const existing = comments.find(c => c.user && c.user.type === 'Bot' && c.body && c.body.startsWith(mark));
    const res = existing
      ? await github.rest.issues.updateComment({ owner, repo, comment_id: existing.id, body })
      : await github.rest.issues.createComment({ owner, repo, issue_number, body });
    core.setOutput('comment-url', res.data.html_url);
  } catch (err) {
    core.warning(`Couldn't post the preview comment (${err.status || ''} ${err.message}). ` +
      'The job needs `permissions: pull-requests: write`; pull requests from forks get a read-only token.');
  }
}

module.exports = { run, render, marker };
