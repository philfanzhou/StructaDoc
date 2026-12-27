<script setup lang="ts">
import { computed, onMounted, onUnmounted, reactive, ref, watch } from 'vue'
import { get, mutate, upload, type DocumentItem, type DocumentList, type ParseArtifact, type ParseAsset, type ParseBlock, type ParseBlockList, type ParseExecutionStatus, type ParsePage, type ParseRun } from '../api'
import BlocksResultPanel from '../components/results/BlocksResultPanel.vue'
import DocumentResultPanel from '../components/results/DocumentResultPanel.vue'
import LayoutResultPanel from '../components/results/LayoutResultPanel.vue'
import ResourcesResultPanel from '../components/results/ResourcesResultPanel.vue'
import { message } from '../messages'
import { session } from '../session'

const busy = ref(false)
const documents = ref<DocumentItem[]>([])
const selectedDocument = ref<DocumentItem>()
const runs = ref<ParseRun[]>([])
const selectedRun = ref<ParseRun>()
const blocks = ref<ParseBlock[]>([])
const pages = ref<ParsePage[]>([])
const assets = ref<ParseAsset[]>([])
const artifacts = ref<ParseArtifact[]>([])
const fileNameFilter = ref('')
const statusFilter = ref('')
const share = ref({ issuer: '', subject: '', permissions: ['read', 'parse', 'export'] })

const permissionLabels: Record<string, string> = { read: '查看文档与结果', parse: '开始或取消解析', export: '导出结果', delete: '删除文档与解析记录', share: '管理共享权限' }

const statusText: Record<string, string> = { queued: '排队中', claimed: '正在准备解析', running: '解析中', 'retry-wait': '等待重试', 'cancel-requested': '正在取消', succeeded: '已完成', failed: '失败', cancelled: '已取消' }
const finalStatuses = ['succeeded', 'failed', 'cancelled']
const canAdmin = computed(() => session.value?.isAdministrator === true)
const canCancelRun = computed(() => selectedRun.value !== undefined && !finalStatuses.includes(selectedRun.value.status))

// A Host started without Workers still accepts uploads and still queues Parse Runs, and nothing on
// this page could otherwise tell that from a queue about to move. Nobody with a browser can fix it,
// which is exactly why it has to be said rather than left to look like parsing being broken.
const parseExecution = ref<ParseExecutionStatus>()
const parsingHalted = computed(() => parseExecution.value?.workerEnabled === false)
// The other reason a parse cannot start, and the one a fresh deployment starts in: the official
// endpoint is configured as the default but nobody has entered its token yet. Only an administrator
// can, so this is said here rather than left to a refusal in English on the next click.
const providerCredentialMissing = computed(() => parseExecution.value?.providerCredentialMissing === true)

async function loadParseExecution() {
  try { parseExecution.value = await get<ParseExecutionStatus>('/api/v1/parse-execution') }
  catch { parseExecution.value = undefined }
}

// Parsing runs on the service and finishes without telling the browser, so anything unfinished on
// screen has to be read again. Polling is tied to what is actually unfinished rather than left
// running: a workspace showing only completed work makes no requests at all.
const pollIntervalMs = 3000
function isUnfinished(status?: string | null) { return !!status && !finalStatuses.includes(status) }
const hasUnfinishedWork = computed(() =>
  runs.value.some(run => isUnfinished(run.status))
  || documents.value.some(document => isUnfinished(document.latestParseStatus)))

function prettyBytes(bytes: number) { if (bytes < 1024) return `${bytes} B`; if (bytes < 1048576) return `${(bytes / 1024).toFixed(1)} KB`; return `${(bytes / 1048576).toFixed(1)} MB` }
function prettyDate(value: string) { return new Intl.DateTimeFormat('zh-CN', { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(value)) }

// ---------------------------------------------------------------------------------------------
// Document-list pages
//
// The list endpoint pages through documents with an opaque server cursor, and the workspace shows
// one page of at most `documentPageSize` rows at a time. Page 1 is requested without a cursor;
// “下一页” sends the cursor the previous response returned, and “上一页” replays the cursors the
// browser already used, so going back never asks the server for anything the screen has already
// seen. The page number is how far the user has walked, not a total: cursor traversal is not a
// snapshot and never says how many pages exist.
// ---------------------------------------------------------------------------------------------
const documentPageSize = 100
const currentPage = ref(1)
const nextCursor = ref<string>()
// cursorHistory[i] is the cursor that produced page i+2; its length is always currentPage - 1.
const cursorHistory = ref<string[]>([])
const loadingPage = ref(false)
const hasNextPage = computed(() => nextCursor.value !== undefined)

// Every list request carries the generation it started in. A user action — navigation, a filter
// change, a refresh, an upload — claims a new generation, so a delayed response from any earlier
// request is dropped instead of overwriting the page or filter the user is already looking at.
let listGeneration = 0
let listUnmounted = false

// `quiet` is what a background refresh passes. A poll that fails while the user is reading a result
// must not take over the screen with a toast; a refresh the user asked for still reports. A quiet
// pass also leaves the generation alone and stands aside while a user request is in flight, so
// polling reloads the page on screen without ever racing or undoing a navigation.
async function requestDocumentPage(page: number, history: string[], quiet: boolean) {
  if (listUnmounted) return false
  if (quiet && loadingPage.value) return false
  const generation = quiet ? listGeneration : ++listGeneration
  const cursor = page <= 1 ? undefined : history[page - 2]
  const query = new URLSearchParams({ limit: String(documentPageSize) })
  if (cursor !== undefined) query.set('cursor', cursor)
  if (fileNameFilter.value.trim()) query.set('fileName', fileNameFilter.value.trim())
  if (statusFilter.value) query.set('parseStatus', statusFilter.value)
  if (!quiet) loadingPage.value = true
  try {
    const result = await get<DocumentList>(`/api/v1/documents?${query}`)
    // The page, its cursor history, and the list itself are committed together only after a
    // successful, still-current response; a superseded or post-unmount reply changes nothing.
    if (listUnmounted || generation !== listGeneration) return false
    documents.value = result.items
    nextCursor.value = result.nextCursor ?? undefined
    currentPage.value = page
    cursorHistory.value = history
    return true
  }
  catch (e) {
    // A failed navigation keeps the current rows, page, and history exactly as they are, reports
    // when the user asked for it, and can simply be pressed again.
    if (!listUnmounted && generation === listGeneration && !quiet) message((e as Error).message, true)
    return false
  }
  finally {
    if (generation === listGeneration && !quiet) loadingPage.value = false
  }
}

async function goToNextPage() {
  const cursor = nextCursor.value
  if (cursor === undefined || loadingPage.value) return
  await requestDocumentPage(currentPage.value + 1, [...cursorHistory.value, cursor], false)
}

async function goToPreviousPage() {
  if (currentPage.value <= 1 || loadingPage.value) return
  await requestDocumentPage(currentPage.value - 1, cursorHistory.value.slice(0, currentPage.value - 2), false)
}

// A refresh the user asked for starts over from the first page, so a newly uploaded document is
// visible immediately instead of hiding above whichever cursor page the screen happened to be on.
// A background refresh stays on the current page and only refreshes what is on screen.
async function loadDocuments(quiet = false) {
  if (quiet) return requestDocumentPage(currentPage.value, cursorHistory.value, true)
  return requestDocumentPage(1, [], false)
}

async function onFiles(files: FileList | null) {
  if (!files?.length) return
  busy.value = true
  try { for (const file of Array.from(files)) await upload(file); message(`已上传 ${files.length} 个文档`); await loadDocuments() }
  catch (e) { message((e as Error).message, true) } finally { busy.value = false }
}

async function openDocument(document: DocumentItem) {
  selectedDocument.value = document; runs.value = []; selectedRun.value = undefined; clearRunResult()
  try {
    const documentRuns = await get<ParseRun[]>(`/api/v1/documents/${document.id}/parse-runs`)
    if (!stillSelectedDocument(document.id)) return
    runs.value = documentRuns
  }
  catch (e) { if (stillSelectedDocument(document.id)) message((e as Error).message, true) }
}

async function createParse() {
  if (!selectedDocument.value) return
  busy.value = true
  try { await mutate(`/api/v1/documents/${selectedDocument.value.id}/parse-runs`, 'POST', { options: {}, maxAttempts: 3 }); message('解析任务已提交，正在排队'); await openDocument(selectedDocument.value); await loadDocuments() }
  catch (e) { message((e as Error).message, true) } finally { busy.value = false }
}

// ---------------------------------------------------------------------------------------------
// Result presentation
//
// A Parse Run's value is its canonical result — Pages, Blocks with reading order and bounding
// boxes, Assets, and Artifacts — and each of those is a separate authorized read. They are shown
// as tabs over one selection rather than one scrolling column, because a reader is either checking
// how the document reads, or checking whether the parser got its structure right, and those two
// want different things on screen.
// ---------------------------------------------------------------------------------------------

type ResultTab = 'document' | 'blocks' | 'layout' | 'resources'
const clean = ref(false)
const resultTab = ref<ResultTab>('document')
type ResultTabState = {
  runId?: string
  selection: number
  activated: boolean
  loading: boolean
  loaded: boolean
}

function createTabState(): ResultTabState {
  return { runId: undefined, selection: 0, activated: false, loading: false, loaded: false }
}

const tabStates = reactive<Record<ResultTab, ResultTabState>>({
  document: createTabState(),
  blocks: createTabState(),
  layout: createTabState(),
  resources: createTabState(),
})
let resultSelection = 0

// Blocks arrive one cursor page at a time. There is no count endpoint, so the number on screen is
// what has been loaded, never a total this page does not know.
const blockPageSize = 200
const nextBlockSequence = ref<number>()
const loadingBlocks = ref(false)
const hasMoreBlocks = computed(() => nextBlockSequence.value !== undefined)

const layoutPageNumber = ref<number>()
const layoutBlocks = ref<ParseBlock[]>([])
const layoutIncomplete = ref(false)
const selectedBlockId = ref<string>()
let layoutPageRequest = 0

const hasMarkdown = computed(() => artifacts.value.some(artifact => artifact.type === 'markdown'))

function clearRunResult() {
  resultSelection += 1
  layoutPageRequest += 1
  blocks.value = []; pages.value = []; assets.value = []; artifacts.value = []
  nextBlockSequence.value = undefined; layoutBlocks.value = []; layoutPageNumber.value = undefined
  layoutIncomplete.value = false; selectedBlockId.value = undefined; loadingBlocks.value = false
  resultTab.value = 'document'
  for (const state of Object.values(tabStates)) {
    Object.assign(state, {
      runId: selectedRun.value?.id,
      selection: resultSelection,
      activated: false,
      loading: false,
      loaded: false,
    })
  }
}

// Run-list reads follow the same selection rule as result reads below. The request owns the
// Document it started for; a later selection owns the screen, whether the old request succeeds or
// fails.
function stillSelectedDocument(documentId: string) { return selectedDocument.value?.id === documentId }

// Every result read below is checked against both the current Run and the selection generation once
// it returns. The generation also makes opening a Run again a fresh lifecycle rather than allowing
// a request from an earlier visit to finish into its new panel.
function stillSelected(runId: string, selection = resultSelection) {
  return selectedRun.value?.id === runId && resultSelection === selection
}

type MetadataRequest<T> = {
  runId: string
  selection: number
  promise: Promise<T>
}

let artifactsLoadedSelection: number | undefined
let assetsLoadedSelection: number | undefined
let pagesLoadedSelection: number | undefined
let artifactsRequest: MetadataRequest<ParseArtifact[]> | undefined
let assetsRequest: MetadataRequest<ParseAsset[]> | undefined
let pagesRequest: MetadataRequest<ParsePage[]> | undefined

async function ensureArtifacts(runId: string, selection: number) {
  if (artifactsLoadedSelection === selection && stillSelected(runId, selection)) return true
  let request = artifactsRequest
  if (!request || request.runId !== runId || request.selection !== selection) {
    request = {
      runId,
      selection,
      promise: get<ParseArtifact[]>(`/api/v1/parse-runs/${runId}/artifacts`),
    }
    artifactsRequest = request
  }

  try {
    const artifactList = await request.promise
    if (!stillSelected(runId, selection)) return false
    artifacts.value = artifactList
    artifactsLoadedSelection = selection
    return true
  } finally {
    if (artifactsRequest === request) artifactsRequest = undefined
  }
}

async function ensureAssets(runId: string, selection: number) {
  if (assetsLoadedSelection === selection && stillSelected(runId, selection)) return true
  let request = assetsRequest
  if (!request || request.runId !== runId || request.selection !== selection) {
    request = {
      runId,
      selection,
      promise: get<ParseAsset[]>(`/api/v1/parse-runs/${runId}/assets`),
    }
    assetsRequest = request
  }

  try {
    const assetList = await request.promise
    if (!stillSelected(runId, selection)) return false
    assets.value = assetList
    assetsLoadedSelection = selection
    return true
  } finally {
    if (assetsRequest === request) assetsRequest = undefined
  }
}

async function ensurePages(runId: string, selection: number) {
  if (pagesLoadedSelection === selection && stillSelected(runId, selection)) return true
  let request = pagesRequest
  if (!request || request.runId !== runId || request.selection !== selection) {
    request = {
      runId,
      selection,
      promise: get<ParsePage[]>(`/api/v1/parse-runs/${runId}/pages`),
    }
    pagesRequest = request
  }

  try {
    const pageList = await request.promise
    if (!stillSelected(runId, selection)) return false
    pages.value = pageList
    pagesLoadedSelection = selection
    return true
  } finally {
    if (pagesRequest === request) pagesRequest = undefined
  }
}

async function openRun(run: ParseRun) {
  selectedRun.value = run
  clearRunResult()
  const selection = resultSelection
  await activateTab('document', run.id, selection)
  if (!stillSelected(run.id, selection) || !tabStates.document.loaded) return
  // Without a rendered document there is nothing on the first tab, so open where the result is.
  // Do not move a user who already chose another tab while the Artifact request was in flight.
  if (!hasMarkdown.value && resultTab.value === 'document') {
    resultTab.value = 'blocks'
    await activateTab('blocks', run.id, selection)
  }
}

async function fetchBlocks(reset: boolean, runId: string, selection: number) {
  if (!stillSelected(runId, selection)) return false
  // Only appending is guarded against a second start: a reset belongs to a selection the user just
  // made, and dropping it would leave the panel claiming the result has no content blocks.
  // `nextSequence` is a Block sequence and sequences start at zero, so absence is the only end
  // marker; treating a falsy cursor as the end would stop after the first page.
  if (!reset && (loadingBlocks.value || nextBlockSequence.value === undefined)) return false
  loadingBlocks.value = true
  try {
    const query = new URLSearchParams({ limit: String(blockPageSize) })
    if (!reset) query.set('afterSequence', String(nextBlockSequence.value))
    const page = await get<ParseBlockList>(`/api/v1/parse-runs/${runId}/blocks?${query}`)
    if (!stillSelected(runId, selection)) return false
    blocks.value = reset ? page.items : [...blocks.value, ...page.items]
    nextBlockSequence.value = page.nextSequence ?? undefined
    return true
  } finally {
    if (stillSelected(runId, selection)) loadingBlocks.value = false
  }
}

// The layout view reads one page at a time through the Blocks endpoint's own page filter, so it
// does not depend on how far the sequential list above happens to have been scrolled.
async function fetchLayoutPage(pageNumber: number, runId: string, selection: number) {
  if (!stillSelected(runId, selection)) return false
  layoutPageNumber.value = pageNumber
  selectedBlockId.value = undefined
  const page = await get<ParseBlockList>(`/api/v1/parse-runs/${runId}/blocks?pageNumber=${pageNumber}&limit=1000`)
  if (!stillSelected(runId, selection) || layoutPageNumber.value !== pageNumber) return false
  layoutBlocks.value = page.items
  layoutIncomplete.value = page.nextSequence !== undefined && page.nextSequence !== null
  return true
}

async function activateTab(
  tab: ResultTab,
  runId = selectedRun.value?.id,
  selection = resultSelection,
) {
  if (!runId || !stillSelected(runId, selection)) return
  const state = tabStates[tab]
  if (state.runId !== runId || state.selection !== selection) return
  state.activated = true
  if (state.loaded || state.loading) return
  state.loading = true

  try {
    let completed = false
    if (tab === 'document') {
      completed = await ensureArtifacts(runId, selection)
    } else if (tab === 'blocks') {
      const [blocksReady, assetsReady] = await Promise.all([
        fetchBlocks(true, runId, selection),
        ensureAssets(runId, selection),
      ])
      completed = blocksReady && assetsReady
    } else if (tab === 'layout') {
      const [pagesReady, assetsReady] = await Promise.all([
        ensurePages(runId, selection),
        ensureAssets(runId, selection),
      ])
      if (!pagesReady || !assetsReady || !stillSelected(runId, selection)) return
      completed = pages.value.length === 0
        || await fetchLayoutPage(pages.value[0].number, runId, selection)
    } else {
      const [assetsReady, artifactsReady] = await Promise.all([
        ensureAssets(runId, selection),
        ensureArtifacts(runId, selection),
      ])
      completed = assetsReady && artifactsReady
    }

    if (!stillSelected(runId, selection) || state.selection !== selection) return
    state.loaded = completed
  } catch (e) {
    if (stillSelected(runId, selection) && state.selection === selection) {
      message((e as Error).message, true)
    }
  } finally {
    if (stillSelected(runId, selection) && state.selection === selection) {
      state.loading = false
    }
  }
}

async function showTab(tab: ResultTab) {
  resultTab.value = tab
  await activateTab(tab)
}

async function loadMoreBlocks() {
  const runId = selectedRun.value?.id
  const selection = resultSelection
  if (!runId) return
  try {
    await fetchBlocks(false, runId, selection)
  } catch (e) {
    if (stillSelected(runId, selection)) message((e as Error).message, true)
  }
}

async function openLayoutPage(pageNumber: number) {
  const runId = selectedRun.value?.id
  const selection = resultSelection
  if (!runId) return
  const state = tabStates.layout
  const request = ++layoutPageRequest
  state.loading = true
  try {
    await fetchLayoutPage(pageNumber, runId, selection)
  } catch (e) {
    if (stillSelected(runId, selection) && request === layoutPageRequest) {
      message((e as Error).message, true)
    }
  } finally {
    if (stillSelected(runId, selection)
      && state.selection === selection
      && request === layoutPageRequest) {
      state.loading = false
    }
  }
}

async function cancelRun(run: ParseRun) {
  if (!confirm('确认取消这次解析？StructaDoc 会停止本地处理，随后该记录进入“已取消”。已提交给外部解析服务的任务可能继续运行。')) return
  busy.value = true
  try {
    await mutate(`/api/v1/parse-runs/${run.id}/cancel`, 'POST')
    // Cancellation completes as a durable transition some cycles later. The record is still
    // unfinished at this point, which is what keeps the poll below running until it settles.
    message('取消请求已受理')
    await refreshRuns(run.id)
  }
  catch (e) { message((e as Error).message, true) } finally { busy.value = false }
}

// A record the user no longer wants is deletable whether it succeeded or failed, and down to the
// last one — a Document with no Parse Runs is simply an unparsed Document again. Only an unfinished
// run is held back, because the cleanup and the execution Worker would be after the same files;
// cancelling it first is what makes it deletable.
function canDeleteRun(run: ParseRun) { return finalStatuses.includes(run.status) }

async function deleteRun(run: ParseRun) {
  if (!confirm('确认删除这条解析记录？该次解析的结构化内容、图片和结果文件都会被彻底删除，无法恢复。原始上传文件会保留。')) return
  busy.value = true
  try {
    await mutate(`/api/v1/parse-runs/${run.id}`, 'DELETE')
    if (selectedRun.value?.id === run.id) { selectedRun.value = undefined; clearRunResult() }
    message('删除请求已受理，后台正在删除文件和解析记录')
    await refreshRuns(selectedRun.value?.id)
  }
  catch (e) { message((e as Error).message, true) } finally { busy.value = false }
}

async function refreshRuns(keepSelectedId?: string, quiet = false, document = selectedDocument.value) {
  // The Document list is the polling source of truth even when no Document is selected. Refresh it
  // on every pass; the Run list below still belongs only to the selection captured by the caller.
  await loadDocuments(quiet)
  if (!document) return
  try {
    const documentRuns = await get<ParseRun[]>(`/api/v1/documents/${document.id}/parse-runs`)
    if (!stillSelectedDocument(document.id)) return
    runs.value = documentRuns
    if (keepSelectedId) selectedRun.value = documentRuns.find(item => item.id === keepSelectedId) ?? selectedRun.value
  }
  catch (e) {
    if (stillSelectedDocument(document.id) && !quiet) throw e
  }
}

// A background pass keeps the selection where the user left it and stays silent on failure, so a
// service that is briefly unreachable does not clear the screen or interrupt reading.
async function pollProgress() {
  const document = selectedDocument.value
  const previous = selectedRun.value
  // Only while the notice is up. Whoever opens the switch is on another page or another machine, and
  // this is what takes the notice down without asking the user to reload.
  if (parsingHalted.value || providerCredentialMissing.value) await loadParseExecution()
  await refreshRuns(previous?.id, true, document)
  if (!document || !stillSelectedDocument(document.id)) return
  const current = selectedRun.value
  // Result data only exists once a run reaches a final status, so the transition opens the Run.
  // Its tab lifecycle then reads only what the visible panel needs rather than every collection.
  if (previous && current && isUnfinished(previous.status) && !isUnfinished(current.status)) {
    await openRun(current)
  }
}

let pollHandle: number | undefined
let pollInFlight = false
let pollingUnmounted = false
function stopPolling() {
  if (pollHandle !== undefined) { window.clearTimeout(pollHandle); pollHandle = undefined }
}

function schedulePolling() {
  if (pollingUnmounted || pollHandle !== undefined || pollInFlight || !hasUnfinishedWork.value) return
  // A one-shot timer is scheduled from `finally`, after the pass relinquishes its in-flight slot.
  // That keeps failures retryable without letting a slow pass overlap the next interval.
  pollHandle = window.setTimeout(async () => {
    pollHandle = undefined
    pollInFlight = true
    try { await pollProgress() }
    catch { /* a background failure stays quiet and the next pass still runs */ }
    finally { pollInFlight = false; schedulePolling() }
  }, pollIntervalMs)
}

watch(hasUnfinishedWork, unfinished => {
  if (unfinished) schedulePolling()
  else stopPolling()
})

onUnmounted(() => { pollingUnmounted = true; listUnmounted = true; stopPolling() })

async function deleteCurrent() {
  if (!selectedDocument.value || !confirm(`确认删除“${selectedDocument.value.originalFileName}”？后台会删除原始文件、所有解析记录、结构化内容、图片和结果文件，删除后无法恢复。`)) return
  try { await mutate(`/api/v1/documents/${selectedDocument.value.id}`, 'DELETE'); selectedDocument.value = undefined; message('删除请求已受理，后台正在删除文件和解析记录'); await loadDocuments() }
  catch (e) { message((e as Error).message, true) }
}

async function grantAccess() {
  if (!selectedDocument.value) return
  try { await mutate(`/api/v1/documents/${selectedDocument.value.id}/access-grants`, 'POST', share.value); message('访问权限已保存') }
  catch (e) { message((e as Error).message, true) }
}

onMounted(() => Promise.all([loadDocuments(), loadParseExecution()]))
</script>

<template>
  <header class="page-header"><div><p class="eyebrow">WORKSPACE</p><h1>你的文档</h1><p>上传文档，查看解析进度和结果，下载需要的文件。</p></div></header>

  <div v-if="parsingHalted" class="notice-banner">
    <div>本服务未启用后台解析处理（Worker），新建的解析任务会一直停留在“排队中”。这一项由部署方在启动参数中固定（<code>Worker__Enabled</code>），无法在网页上修改。</div>
  </div>

  <div v-if="providerCredentialMissing" class="notice-banner">
    <div>默认解析提供方还没有填写凭据，“开始新解析”会被拒绝。文档可以正常上传和保存，等管理员在管理后台填入 API Token 之后再解析即可。</div>
  </div>

  <section class="upload-zone" @dragover.prevent @drop.prevent="onFiles($event.dataTransfer?.files || null)">
    <div><strong>把文档拖到这里</strong><span>PDF、Word、PowerPoint、Excel；支持多文件</span></div>
    <label class="primary file-button">选择文件<input type="file" multiple hidden @change="onFiles(($event.target as HTMLInputElement).files)"></label>
  </section>
  <section class="toolbar"><input v-model="fileNameFilter" placeholder="按文件名筛选" @keyup.enter="loadDocuments()"><select v-model="statusFilter" @change="loadDocuments()"><option value="">全部状态</option><option value="unparsed">未解析</option><option value="queued">排队中</option><option value="running">解析中</option><option value="succeeded">已完成</option><option value="failed">失败</option></select><button class="ghost" @click="loadDocuments()">刷新</button><span v-if="hasUnfinishedWork" class="auto-refresh">解析进行中，状态每 {{ pollIntervalMs / 1000 }} 秒自动刷新</span></section>
  <div class="workspace-grid">
    <section class="panel document-list">
      <button v-for="document in documents" :key="document.id" class="document-row" :class="{ selected: selectedDocument?.id === document.id }" @click="openDocument(document)">
        <span class="file-type">{{ document.extension.replace('.', '').slice(0, 4).toUpperCase() }}</span><span class="file-copy"><strong>{{ document.originalFileName }}</strong><small>{{ prettyBytes(document.sizeBytes) }} · {{ prettyDate(document.createdAt) }}</small></span><span class="status" :class="document.latestParseStatus">{{ statusText[document.latestParseStatus || ''] || '未解析' }}</span>
      </button>
      <nav v-if="currentPage > 1 || hasNextPage" class="document-pagination" aria-label="文档列表分页">
        <button type="button" :disabled="currentPage <= 1 || loadingPage" @click="goToPreviousPage">上一页</button>
        <span aria-live="polite">第 {{ currentPage }} 页</span>
        <button type="button" :disabled="!hasNextPage || loadingPage" @click="goToNextPage">下一页</button>
      </nav>
      <div v-if="!documents.length" class="empty"><strong>还没有符合条件的文档</strong><span>上传一个文件，开始第一次结构化解析。</span></div>
    </section>
    <section class="panel detail" v-if="selectedDocument">
      <div class="detail-head"><div><p class="eyebrow">DOCUMENT</p><h2>{{ selectedDocument.originalFileName }}</h2><p>{{ selectedDocument.mediaType }} · SHA-256 {{ selectedDocument.sha256.slice(0, 12) }}…</p></div><button class="danger-link" @click="deleteCurrent">删除</button></div>
      <div class="actions"><button class="primary" :disabled="busy" @click="createParse">开始新解析</button><a class="secondary button-link" :href="`/api/v1/documents/${selectedDocument.id}/content`">下载原文</a></div>
      <div class="run-list"><h3>解析记录</h3><div v-for="run in runs" :key="run.id" class="run-row" :class="{ selected: selectedRun?.id === run.id }"><button class="run-open" @click="openRun(run)"><span><strong>{{ run.providerType }}</strong><small>{{ prettyDate(run.createdAt) }} · 第 {{ run.attemptCount }}/{{ run.maxAttempts }} 次尝试</small></span><span class="status" :class="run.status">{{ statusText[run.status] || run.status }}</span></button><button v-if="canDeleteRun(run)" class="danger-link run-delete" :disabled="busy" title="删除这条解析记录及其全部结果" @click="deleteRun(run)">删除</button></div><p v-if="!runs.length" class="muted">尚未创建解析任务。</p></div>
      <template v-if="selectedRun">
        <div v-if="selectedRun.errorMessage" class="inline-error">{{ selectedRun.errorCode }}：{{ selectedRun.errorMessage }}</div>
        <div v-if="canCancelRun" class="run-actions"><button class="secondary" :disabled="busy" @click="cancelRun(selectedRun)">取消解析</button><span>StructaDoc 会停止本地处理，但已提交给外部解析服务的任务可能继续运行。</span></div>
        <div class="export-row"><label><input type="checkbox" v-model="clean"> 阅读版</label><span>导出</span><a v-for="format in ['markdown','html','zip','pdf']" :key="format" :href="`/api/v1/parse-runs/${selectedRun.id}/exports/${format}${clean && format !== 'pdf' ? '?mode=clean' : ''}`">{{ format.toUpperCase() }}</a></div>

        <nav class="result-tabs">
          <button :class="{ active: resultTab === 'document' }" @click="showTab('document')">文档</button>
          <button :class="{ active: resultTab === 'blocks' }" @click="showTab('blocks')">结构<small>{{ blocks.length }}{{ hasMoreBlocks ? '+' : '' }}</small></button>
          <button :class="{ active: resultTab === 'layout' }" @click="showTab('layout')">版面<small>{{ pages.length }}</small></button>
          <button :class="{ active: resultTab === 'resources' }" @click="showTab('resources')">资源<small>{{ assets.length + artifacts.length }}</small></button>
        </nav>

        <DocumentResultPanel
          :clean="clean"
          v-if="tabStates.document.activated"
          v-show="resultTab === 'document'"
          :key="selectedRun.id"
          :run-id="selectedRun.id"
          :artifacts="artifacts"
          :loading="tabStates.document.loading"
          :loaded="tabStates.document.loaded" />
        <BlocksResultPanel
          v-if="tabStates.blocks.activated"
          v-show="resultTab === 'blocks'"
          :key="selectedRun.id"
          :run-id="selectedRun.id"
          :blocks="blocks"
          :assets="assets"
          :loading="tabStates.blocks.loading"
          :loaded="tabStates.blocks.loaded"
          :loading-more="loadingBlocks"
          :has-more="hasMoreBlocks"
          :page-size="blockPageSize"
          @load-more="loadMoreBlocks" />
        <LayoutResultPanel
          v-if="tabStates.layout.activated"
          v-show="resultTab === 'layout'"
          :key="selectedRun.id"
          :run-id="selectedRun.id"
          :pages="pages"
          :page-number="layoutPageNumber"
          :blocks="layoutBlocks"
          :incomplete="layoutIncomplete"
          :selected-block-id="selectedBlockId"
          :assets="assets"
          :loading="tabStates.layout.loading"
          :loaded="tabStates.layout.loaded"
          @select-page="openLayoutPage"
          @select-block="selectedBlockId = $event" />
        <ResourcesResultPanel
          v-if="tabStates.resources.activated"
          v-show="resultTab === 'resources'"
          :key="selectedRun.id"
          :run-id="selectedRun.id"
          :assets="assets"
          :artifacts="artifacts"
          :loading="tabStates.resources.loading"
          :loaded="tabStates.resources.loaded" />
      </template>
      <details v-if="selectedDocument.ownedByCurrentUser || canAdmin" class="share-box"><summary>共享访问</summary><label>身份平台地址（OIDC issuer）<input v-model="share.issuer" placeholder="https://identity.example.com"></label><label>用户标识（subject）<input v-model="share.subject" placeholder="身份平台分配的 sub 值"></label><fieldset><legend>权限</legend><label v-for="permission in ['read','parse','export','delete','share']" :key="permission"><input v-model="share.permissions" type="checkbox" :value="permission"> {{ permissionLabels[permission] }}</label></fieldset><p class="hint">用户身份由平台地址和用户标识共同确定，不能用姓名或邮箱代替。导出权限控制打包导出；有查看权限的人仍可下载原文和结果文件。</p><button class="secondary" @click="grantAccess">保存授权</button></details>
    </section>
    <section v-else class="panel detail empty-detail"><span class="big-number">01</span><h2>选择一个文档</h2><p>查看解析记录、结构化内容、图片和结果文件，或导出解析结果。</p></section>
  </div>
</template>

<style scoped>
.auto-refresh{display:flex;align-items:center;font-size:11px;color:#57816e}
.document-pagination{display:flex;align-items:center;justify-content:space-between;gap:9px;font-size:11px;color:var(--muted);margin-top:10px}
.document-pagination button{border:1px solid var(--line);background:#fff;color:var(--green);font-size:11px;padding:5px 9px;border-radius:3px}
.document-pagination button:disabled{color:#9aa59f;background:#f2f4f2;cursor:default}
.run-row{display:flex;align-items:center;border:1px solid var(--line);background:#fff;margin-bottom:7px}
.run-row.selected{border-color:#4d8268;background:#f0f6f2}
.run-open{flex:1;min-width:0;display:flex;justify-content:space-between;align-items:center;gap:10px;text-align:left;border:0;background:transparent;padding:12px}
.run-delete{align-self:center;font-size:11px;padding:6px 12px}
.run-delete:disabled{opacity:.5;cursor:default}
.run-actions{display:flex;align-items:center;gap:10px;margin:12px 0}
.run-actions span{font-size:11px;color:#5c6b62;line-height:1.5}

/* Result tabs */
.result-tabs{display:flex;gap:2px;border-bottom:1px solid var(--line);margin-top:22px}
.result-tabs button{border:0;background:transparent;padding:11px 16px;font-size:13px;font-weight:700;color:var(--muted);border-bottom:2px solid transparent;display:flex;align-items:center;gap:7px}
.result-tabs button:hover{color:var(--ink)}
.result-tabs button.active{color:var(--green);border-bottom-color:var(--green)}
.result-tabs small{font-size:10px;font-weight:700;background:#e7eee9;color:#57816e;padding:2px 7px;border-radius:20px}
.result-tabs button.active small{background:var(--mint);color:var(--green)}
</style>
