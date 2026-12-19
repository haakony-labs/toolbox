const test = require('node:test')
const assert = require('node:assert/strict')
const { pairDevices } = require('../app/sound.cjs')

test('a phone device pairs its output with an input on the same card', () => {
  const card = name => ({ 'device.name': name, 'device.class': 'sound' })
  const sinks = [
    { name: 'alsa_output.usb-Jabra-00.analog-stereo', description: 'Jabra Link 380', monitor_source: 'alsa_output.usb-Jabra-00.analog-stereo.monitor', properties: card('alsa_card.usb-Jabra-00') },
    { name: 'alsa_output.pci-hdmi', description: 'HDMI', monitor_source: 'alsa_output.pci-hdmi.monitor', properties: card('alsa_card.pci') }
  ]
  const sources = [
    { name: 'alsa_output.usb-Jabra-00.analog-stereo.monitor', monitor_source: 'alsa_output.usb-Jabra-00.analog-stereo', properties: { 'device.name': 'alsa_card.usb-Jabra-00', 'device.class': 'monitor' } },
    { name: 'alsa_input.usb-Jabra-00.mono-fallback', monitor_source: '', properties: card('alsa_card.usb-Jabra-00') },
    { name: 'alsa_input.usb-Webcam.analog-stereo', monitor_source: '', properties: card('alsa_card.usb-Webcam') }
  ]
  assert.deepEqual(pairDevices(sinks, sources), [
    { id: sinks[0].name, label: 'Jabra Link 380', monitor: sinks[0].monitor_source, input: 'alsa_input.usb-Jabra-00.mono-fallback' },
    { id: sinks[1].name, label: 'HDMI', monitor: 'alsa_output.pci-hdmi.monitor', input: '' }
  ])
})
