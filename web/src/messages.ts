import { ref } from 'vue'

function timedMessage() {
  const text = ref('')
  let timer: number | undefined
  function show(value: string) {
    window.clearTimeout(timer)
    text.value = value
    timer = window.setTimeout(() => { text.value = '' }, 5000)
  }
  return { text, show }
}

const errors = timedMessage()
const notices = timedMessage()
export const error = errors.text
export const notice = notices.text

export function message(value: string, failure = false) {
  const target = failure ? errors : notices
  target.show(value)
}
