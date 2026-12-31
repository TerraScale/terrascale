import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { createInterface } from 'node:readline'
import { readFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { join } from 'node:path'

const { COMMENT_TOKEN, ...env } = process.env
const event = JSON.parse(readFileSync(env.GITHUB_EVENT_PATH, 'utf8'))
const app = env.TERRASCALE_ACTION_APP
const marker = `<!-- terrascale-preview-${app} -->`
const issues = `${env.GITHUB_API_URL}/repos/${env.GITHUB_REPOSITORY}/issues`

async function run(...args) {
  const child = spawn(env.ACTION_CLI, [...args, '--name', app, '--json'], {
    cwd: event.action === 'closed' ? env.GITHUB_WORKSPACE : env.ACTION_DIRECTORY,
    env: { ...env, TS_CACHE_DIR: join(homedir(), '.cache', 'terrascale') },
    stdio: ['ignore', 'pipe', 'pipe']
  })
  let stdout = ''
  let stderr = ''
  child.stdout.setEncoding('utf8')
  child.stdout.on('data', chunk => {
    stdout += chunk
    if (stdout.length > 8 * 1024 * 1024) child.kill()
  })
  const lines = createInterface({ input: child.stderr })
  lines.on('line', line => {
    if (line === 'Waiting for another copy to finish' || /^Copying preview data  [0-9]+\/[0-9]+ documents$/.test(line)) console.log(line)
    else stderr = (stderr + line + '\n').slice(-8192)
  })
  const [status] = await once(child, 'close')
  if (status === 0) return JSON.parse(stdout)
  let message
  try {
    const result = JSON.parse(stdout)
    message = result.error || result.message || 'Could not run ts.'
  } catch {
    message = stderr || 'Could not run ts.'
  }
  message = String(message)
  for (const secret of [COMMENT_TOKEN, env.ACTIONS_ID_TOKEN_REQUEST_TOKEN]) {
    if (secret) message = message.replaceAll(secret, '[redacted]')
  }
  throw new Error(message.split(/\r?\n/).slice(-9).join('\n').slice(-1800))
}

async function api(path, method = 'GET', body) {
  const response = await fetch(issues + path, {
    method,
    redirect: 'error',
    headers: { authorization: 'Bearer ' + COMMENT_TOKEN, 'content-type': 'application/json' },
    body: body && JSON.stringify({ body })
  })
  if (!response.ok) throw new Error(`GitHub comment request failed (HTTP ${response.status}).`)
  return response.json()
}

async function findComment(path) {
  for (let page = 1; ; page++) {
    const comments = await api(`${path}?per_page=100&page=${page}`)
    const comment = comments.find(c => c.user.login === 'github-actions[bot]' && c.body.startsWith(marker + '\n'))
    if (comment || comments.length < 100) return comment
  }
}

function escapeText(value) {
  return String(value).replace(/[^a-zA-Z0-9 \n]/gu, c => `&#${c.codePointAt(0)};`)
}

async function preview() {
  const pr = event.pull_request
  if (pr.head.repo?.id !== event.repository.id) {
    console.log('Skipping preview. Fork pull requests have no deployment token.')
    return
  }
  const path = `/${pr.number}/comments`
  const key = `pr-${pr.number}`
  const commit = `Commit <code>${escapeText(pr.head.sha)}</code>`
  let text
  try {
    if (event.action === 'closed') {
      await run('preview', 'delete', '--key', key, '--yes')
      text = 'Preview removed.'
    } else {
      const { preview, timingsMs } = await run('preview', '--key', key)
      const url = new URL(preview.url)
      if (url.protocol !== 'https:' || !/^[0-9a-f]{64}$/.test(preview.version)) throw new Error('Invalid preview response.')
      const data = { empty: 'Empty databases with the production schema', copy: 'A copy of production data', live: 'Live production data' }[preview.data]
      if (!data || preview.key !== key) throw new Error('Check the CLI version and preview data settings.')
      text = `[Open preview](<${url.href}>)\n\n${data}.${preview.sharesLiveBuckets ? ' Buckets are live.' : ''}\n\nBuild ${Math.round(timingsMs.buildMs)} ms · Total ${Math.round(timingsMs.totalMs)} ms`
    }
  } catch (error) {
    text = `Preview failed.\n\n<pre>${escapeText(error.message)}</pre>`
    process.exitCode = 1
  }
  const body = [marker, text, commit].filter(Boolean).join('\n\n')
  const comment = await findComment(path)
  await api(comment ? '/comments/' + comment.id : path, comment ? 'PATCH' : 'POST', body)
}

try {
  if (env.GITHUB_EVENT_NAME === 'pull_request') await preview()
  else if (env.GITHUB_EVENT_NAME === 'push') {
    await run('deploy')
    console.log('Production deployed.')
  } else throw new Error('Expected push or pull_request.')
} catch (error) {
  console.error('TerraScale: ' + error.message.replace(/[\r\n]/g, ' '))
  process.exitCode = 1
}
