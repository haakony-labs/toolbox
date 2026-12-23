// --call-test with TOOLBOX_TEST_SAMPLE: plays a sample call from its button, as a person does, and
// reports the words on screen while it plays. tools/sample-test.sh checks them.
window.addEventListener('DOMContentLoaded', () => (async () => {
  const report = (text, exit) => window.__TAURI_INTERNALS__.invoke('test_report', { text, exit })
  await window.ready
  // Shown, as it is for a person: a hidden page's timers run once a second.
  await api.show()
  for (let i = 0; !tools.speech && i < 100; i++) await new Promise(resolve => setTimeout(resolve, 100))
  // Connected to the test HelpDesk, which should get the call with its number and its live text.
  $('helpdeskEnabled').click()
  for (let i = 0; linkStage() !== 'new' && i < 100; i++) await new Promise(resolve => setTimeout(resolve, 100))
  $('helpdeskTarget').value = window.__callTestPair
  await helpdeskConnect()
  for (let i = 0; linkStage() !== 'connected' && i < 100; i++) await new Promise(resolve => setTimeout(resolve, 100))
  if (linkStage() !== 'connected') throw Error('HelpDesk should be connected, not ' + linkStage() + ' ' + linkProblem)
  // What the app says, for when the call doesn't start.
  const said = []
  new MutationObserver(() => said.push($('toast').textContent)).observe($('toast'), { childList: true })
  tab('transcripts')
  $('demo').click()
  document.querySelector('[data-call="' + window.__callTestSample + '"]').click()
  for (let i = 0; !practiceAudio.currentTime && i < 300; i++) await new Promise(resolve => setTimeout(resolve, 100))
  if (!practiceAudio.currentTime) {
    throw Error('The sample call did not start: ' + JSON.stringify({ activity, said, status: $('practiceStatus').textContent,
      sound: practiceAudio.context?.state, speech: !!tools.speech, model: !!data.settings.model }))
  }
  await report('PLAYING', false)
  await $('practicePause').onclick()
  const held = practiceAudio.currentTime
  await new Promise(resolve => setTimeout(resolve, 700))
  if (practiceAudio.currentTime !== held || $('practicePause').textContent !== 'Resume') throw Error('Pause did not hold the call')
  await $('practicePause').onclick()
  // What can be read on screen, each time it changes: finished turns, the one being
  // spoken marked with *, and spoken ones that wait for their final words with ~.
  let shown = ''
  const read = node => (node.dataset.spoken ? '*' : node.classList.contains('live') ? '~' : '') + node.querySelector('.utterance > div:last-child').textContent
  const look = async () => {
    const turns = [...timeline.querySelectorAll('.turn')].filter(node => node.checkVisibility()).map(read)
    const now = turns.join(' / ')
    if (now !== shown) await report('SCREEN ' + JSON.stringify({ at: practiceAudio.currentTime, turns }), false)
    shown = now
  }
  while (activity) {
    await look()
    await new Promise(resolve => setTimeout(resolve, 100))
  }
  await look()
  await report('TRANSCRIPT\n' + $('text').value, true)
})().catch(error => window.__TAURI_INTERNALS__.invoke('test_report', { text: 'FAILED ' + (error?.message || error), exit: true })))
