// --call-test with TOOLBOX_TEST_DEMO: the person at a PC whose HelpDesk starts demo conversations.
// tools/demo-test.py is that HelpDesk and plays the sounds. It reads what is reported here.
window.addEventListener('DOMContentLoaded', () => (async () => {
  const report = (text, exit) => window.__TAURI_INTERNALS__.invoke('test_report', { text, exit })
  const until = async (what, ready, seconds = 60) => {
    for (let i = 0; !ready(); i++) {
      if (i > seconds * 20) throw Error('Waited for ' + what + ': ' + JSON.stringify({ demoStage, activity, toast: $('toast').textContent }))
      await new Promise(resolve => setTimeout(resolve, 50))
    }
  }
  const step = name => report('STEP ' + name + ' | ' + $('panelTitle').textContent + ' · ' + $('panelText').textContent + ' | ' + $('toast').textContent, false)
  await window.ready
  await api.show()
  await until('the speech tools', () => tools.speech)
  $('helpdeskEnabled').click()
  await until('the switch', () => linkStage() === 'new')
  $('helpdeskTarget').value = window.__callTestPair
  await helpdeskConnect()
  await until('HelpDesk', () => linkStage() === 'connected')
  // The demo goes to HelpDesk also when the last thing here was a meeting.
  $('callMode').querySelector('[data-mode=meeting]').click()
  await step('ready')
  const answer = async (yes, always) => {
    await until('the question', () => $('demoDialog').open)
    await new Promise(resolve => setTimeout(resolve, 1000))
    if (always) $('demoAlways').click()
    $('demoDialog').querySelector(yes ? '[value=yes]' : '[value=""]').click()
  }
  await answer(false)
  await until('the no', () => !demoStage)
  await step('declined')
  await until('the next question', () => $('demoDialog').open)
  await until('HelpDesk to take it back', () => !$('demoDialog').open)
  if (activity || demoStage) throw Error('A question that was taken back started something')
  await step('taken back')
  await answer(true, true)
  await until('the demo', () => demoStage === 'running')
  if (!data.helpdesk.demo) throw Error('The answer was not kept')
  const first = shownCall
  await step('running')
  await until('the next demo', () => demoStage === 'running' && shownCall !== first)
  await step('running again')
  await until('the end', () => !demoStage && !activity)
  if (unsavedCalls().length) throw Error('A demo counts as unsaved')
  await report('TRANSCRIPT ' + JSON.stringify(first.text), false)
  // An ordinary transcription is never touched.
  $('speechMic').checked = true
  $('speechComputer').checked = false
  $('listen').click()
  await until('an ordinary transcription', () => activity === 'transcribe')
  await step('ordinary')
  await new Promise(resolve => setTimeout(resolve, 3000))
  if (activity !== 'transcribe' || demoStage) throw Error('HelpDesk ended an ordinary transcription')
  $('listen').click()
  await until('its end', () => !activity)
  await step('ordinary done')
  // HelpDesk restarts during a demo: it ends that one when Toolbox is back, and may start the next.
  await until('a demo', () => demoStage === 'running')
  const cut = shownCall
  await step('before the restart')
  await until('the demo after it', () => demoStage === 'running' && shownCall !== cut)
  await step('alone')
  const since = Date.now()
  await until('the end without HelpDesk', () => !demoStage && !activity, 40)
  await step('stopped after ' + Math.round((Date.now() - since) / 1000) + ' s')
  tab('settings')
  page('helpdesk')
  $('helpdeskDemo').scrollIntoView({ block: 'center' })
  if (!$('helpdeskDemo').checked || !$('helpdeskDemo').checkVisibility()) throw Error('The setting is not shown as on')
  await step('settings')
  await new Promise(resolve => setTimeout(resolve, 1000))
  $('helpdeskDemo').click()
  await until('the setting', () => !data.helpdesk.demo)
  await report('DONE', true)
})().catch(error => window.__TAURI_INTERNALS__.invoke('test_report', { text: 'FAILED ' + (error?.message || error), exit: true })))
