import { expect, test } from 'claude-code/testing'

const PANE = {
  plugin: 'follow-the-flow',
  component: 'Pane',
  requestId: 'follow-the-flow',
  props: {
    title: 'Flow',
    isFocused: false,
    bodyColumns: 40,
    placement: 'dock',
    scroll: { offset: 0, bodyRows: 40 },
    view: {},
  },
} as const

test('the full pane draws on every surface', async $ => {
  for (const surface of ['terminal', 'desktop', 'vscode', 'mobile'] as const) {
    const ui = await $.ui.mount({ ...PANE, surface })
    const head = await ui.find({ type: 'Text', text: /session/ })
    expect(head?.text).toBe('0 sessions · none waiting')
    expect((await ui.find({ type: 'Text', text: /^History$/ }))?.text).toBe('History')
    await ui.unmount()
  }
})

test('the widget draws on the desktop app', async $ => {
  const ui = await $.ui.mount({
    ...PANE,
    surface: 'desktop',
    props: { ...PANE.props, placement: 'widget' },
  })
  expect((await ui.find({ type: 'Text', text: /session/ }))?.text).toBe('0 sessions · none waiting')
  await ui.unmount()
})
