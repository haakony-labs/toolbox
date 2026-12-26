'use strict'
// The demo conversation («Demosamtale»): turned on in HelpDesk, which then asks Toolbox to listen.
// The microphone is the customer: Toolbox sends the words and HelpDesk answers aloud. It is one
// ordinary transcription started from outside, so listen() in speech.js does the work, and this file
// decides when it may start and when it must stop.
//
// demoStage: '' none, 'asking' our question is on screen, 'starting', 'running', 'stopping'.
// demoWanted: what HelpDesk asked for last. It can take a demo back, or ask for the next one, while
// the last is still finishing.
let demoStage = '', demoWanted = false, demoLinkTimer
const inDemo = () => !!demoStage && demoStage !== 'asking'
function setDemoStage(stage) {
  demoStage = stage
  document.body.classList.toggle('inDemo', inDemo())
}
// HelpDesk ends a demo when the link has been gone this long, and can't say so then.
const demoLinkWait = 12_000

function refuseDemo(reason) {
  setDemoStage('')
  demoWanted = false
  api.helpdeskDemo(reason).catch(failure)
  renderLink()
}
function startDemo() {
  demoWanted = true
  // Asked again while this one is on its way. After 'stopping', demoEnded() starts the next.
  if (demoStage) return
  if (activity) return refuseDemo('busy')
  if (data.helpdesk.demo) return runDemo()
  setDemoStage('asking')
  api.helpdeskDemo('asking').catch(failure)
  $('demoAlways').checked = false
  $('demoDialog').returnValue = ''
  $('demoDialog').showModal()
  api.show()
}
$('demoDialog').onclose = async () => {
  if (demoStage !== 'asking') return
  setDemoStage('')
  if (!demoWanted) return
  if ($('demoDialog').returnValue !== 'yes') return refuseDemo('not_allowed')
  // Something else can have started from its shortcut meanwhile.
  if (activity) return refuseDemo('busy')
  const always = $('demoAlways').checked
  runDemo()
  if (always) await saveDemo(true)
}
function runDemo() {
  if ((!data.settings.model || !tools.speech) && !engineOf()) return refuseDemo('no_model')
  setDemoStage('starting')
  tab('transcripts')
  return listen(true)
}
// listen() has the microphone and the call. A demo taken back while it was starting ends here.
function demoStarted() {
  setDemoStage('running')
  renderLink()
  if (!demoWanted) stopDemo()
}
// Ends a demo at any stage, and never an ordinary transcription.
function stopDemo() {
  demoWanted = false
  if (demoStage === 'asking') $('demoDialog').close()
  else if (demoStage === 'running') stopSpeech()
}
// `reason` is set when it never started.
function demoEnded(reason) {
  clearTimeout(demoLinkTimer)
  demoLinkTimer = null
  setDemoStage('')
  api.helpdeskDemo(false).catch(failure)
  if (reason && demoWanted) return refuseDemo(reason)
  renderLink()
  if (demoWanted) startDemo()
}
function watchDemoLink(connected) {
  if (connected || !demoStage) {
    clearTimeout(demoLinkTimer)
    demoLinkTimer = null
  } else demoLinkTimer ??= setTimeout(() => {
    demoLinkTimer = null
    if (!demoStage) return
    notify('The demo conversation ended: HelpDesk is not answering.', 8000)
    stopDemo()
  }, demoLinkWait)
}
async function saveDemo(demo) {
  try { await applyState(api.helpdeskConfig({ enabled: data.helpdesk.enabled, demo })) } catch (error) { renderHelpdeskSettings(); failure(error) }
}
$('helpdeskDemo').onchange = () => saveDemo($('helpdeskDemo').checked)
if (api.native) api.helpdeskDemoEvent(start => window.ready.then(() => start ? startDemo() : stopDemo()))
