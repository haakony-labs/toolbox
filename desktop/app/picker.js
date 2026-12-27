'use strict'
const api = window.toolbox
const filter = document.querySelector('input')
const list = document.querySelector('.list')
const footer = document.querySelector('footer')
let entries = [], index = 0, browse = false, group = ''
const folderIcon = document.createElementNS('http://www.w3.org/2000/svg', 'svg')
folderIcon.setAttribute('viewBox', '0 0 24 24')
folderIcon.append(document.createElementNS(folderIcon.namespaceURI, 'path'))
folderIcon.firstChild.setAttribute('d', 'M2 6a2 2 0 0 1 2-2h5l3 3h8a2 2 0 0 1 2 2v10H2z')
function navigate(path, show = true) {
  group = path
  browse = show
  filter.value = ''
  render()
  filter.focus()
}
document.getElementById('tree').onclick = () => navigate('')
document.getElementById('all').onclick = () => navigate('', false)
function back() {
  const names = group.split(' / ')
  names.pop()
  navigate(names.join(' / '), !!group)
}

function select(next) {
  const rows = list.querySelectorAll('button')
  if (!rows.length) return
  index = (next + rows.length) % rows.length
  rows.forEach((row, i) => row.classList.toggle('selected', i === index))
  rows[index].scrollIntoView({ block: 'nearest' })
}

function render() {
  const query = filter.value.trim().toLowerCase()
  list.replaceChildren()
  document.getElementById('tree').classList.toggle('current', browse && !query)
  document.getElementById('all').classList.toggle('current', !browse && !query)
  let visible = entries
  if (browse && !query) {
    const saved = entries.filter(e => e.snippet != null)
    const prefix = group ? group + ' / ' : ''
    const names = new Set(saved.map(e => e.group).filter(g => g && g.startsWith(prefix)).map(g => g.slice(prefix.length).split(' / ')[0]))
    for (const name of names) {
      const folder = document.createElement('button')
      folder.className = 'folder'
      folder.append(folderIcon.cloneNode(true), name)
      folder.dataset.path = prefix + name
      folder.onclick = () => navigate(folder.dataset.path)
      list.append(folder)
    }
    visible = saved.filter(e => e.group === group)
  }
  for (const item of visible) {
    if (![item.name, item.group, item.text].join(' ').toLowerCase().includes(query)) continue
    const row = document.createElement('button')
    row.className = 'row'
    const number = list.children.length + 1
    const key = document.createElement('kbd')
    key.textContent = !browse && !query && number <= 10 ? number % 10 : ''
    row.append(key)
    if (item.preview) {
      const img = document.createElement('img')
      img.src = item.preview
      row.append(img)
    }
    const name = document.createElement('span')
    name.className = 'description'
    name.textContent = item.name || item.text
    if (item.name) {
      const sub = document.createElement('small')
      sub.textContent = [item.group, item.text].filter(Boolean).join(' · ')
      name.append(sub)
    }
    row.append(name)
    row.onclick = () => api.pick(item.id, item.snippet).catch(err => { footer.textContent = err.message })
    if (item.id) row.dataset.id = item.id
    list.append(row)
  }
  if (!list.childElementCount) {
    const empty = document.createElement('div')
    empty.className = 'empty'
    empty.textContent = query ? 'Nothing matches “' + filter.value.trim() + '”.' :
      browse ? group ? 'This folder is empty.' : 'No snippets yet. Add them on the Clipboard page in Toolbox.' :
      'Nothing here yet. Recent copies show while history is on, and your snippets always do.'
    list.append(empty)
  }
  select(0)
}
filter.oninput = render
window.onkeydown = event => {
  const { key } = event
  if (key === 'Tab') navigate('', !browse)
  else if (key === 'ArrowLeft' && browse && !filter.value) back()
  else if (key === 'ArrowRight' && !filter.value && list.children[index]?.dataset.path) list.children[index].click()
  else if (key === 'Escape') {
    if (!filter.value && browse) { event.preventDefault(); return back() }
    if (!filter.value) return api.dismiss()
    filter.value = ''
    render()
  } else if (key === 'Enter') list.children[index]?.click()
  else if (key === 'ArrowDown' || key === 'ArrowUp') select(index + (key === 'ArrowDown' ? 1 : -1))
  else if (key === 'Delete' && !filter.value && list.children[index]?.dataset.id) api.remove(list.children[index].dataset.id)
  else if (!browse && !filter.value && /^[0-9]$/.test(key)) list.children[(Number(key) + 9) % 10]?.click()
  else return
  event.preventDefault()
}
api.actionEvent(payload => {
  if (payload === 'next') return select(index + 1)
  if (payload.reset) { filter.value = group = ''; browse = false }
  entries = payload.entries
  footer.textContent = '↑ ↓ Navigate · Enter to ' + (payload.paste ? 'paste' : 'copy') + ' · Del to remove · Esc to close'
  render()
  filter.focus()
})
