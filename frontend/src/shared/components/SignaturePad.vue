<script setup lang="ts">
import { onMounted, ref } from 'vue'
import UiButton from './UiButton.vue'

// Lienzo de firma con Pointer Events (dedo, pluma o mouse), sin librerías.
// El fondo queda TRANSPARENTE: el servidor rechaza una firma sin píxeles con tinta
// y un fondo opaco contaría como firmado (CustodyVoucherSignature).
defineProps<{ busy?: boolean; signerName?: string }>()
const emit = defineEmits<{ signed: [pngBase64: string]; cancel: [] }>()

const canvas = ref<HTMLCanvasElement | null>(null)
const hasInk = ref(false)
let drawing = false

function context() {
  return canvas.value?.getContext('2d') ?? null
}

onMounted(() => {
  const el = canvas.value
  const ctx = context()
  if (!el || !ctx) return
  const ratio = window.devicePixelRatio || 1
  el.width = el.clientWidth * ratio
  el.height = el.clientHeight * ratio
  ctx.scale(ratio, ratio)
  ctx.lineWidth = 2.5
  ctx.lineCap = 'round'
  ctx.lineJoin = 'round'
  ctx.strokeStyle = '#111827'
})

function point(e: PointerEvent) {
  const r = canvas.value!.getBoundingClientRect()
  return { x: e.clientX - r.left, y: e.clientY - r.top }
}

function start(e: PointerEvent) {
  const ctx = context()
  if (!ctx) return
  canvas.value!.setPointerCapture(e.pointerId)
  drawing = true
  const p = point(e)
  ctx.beginPath()
  ctx.moveTo(p.x, p.y)
  ctx.lineTo(p.x + 0.1, p.y + 0.1) // un toque también deja punto
  ctx.stroke()
  hasInk.value = true
}

function move(e: PointerEvent) {
  const ctx = context()
  if (!drawing || !ctx) return
  const p = point(e)
  ctx.lineTo(p.x, p.y)
  ctx.stroke()
}

function end() {
  drawing = false
}

function clear() {
  const el = canvas.value
  context()?.clearRect(0, 0, el!.width, el!.height)
  hasInk.value = false
}

function sign() {
  if (!hasInk.value || !canvas.value) return
  emit('signed', canvas.value.toDataURL('image/png').replace(/^data:image\/png;base64,/, ''))
}
</script>

<template>
  <div class="flex flex-col gap-3">
    <p class="text-sm text-secondary">
      <template v-if="signerName">Firma de <span class="font-medium text-foreground">{{ signerName }}</span>.</template>
      <template v-else>Dibuja tu firma.</template>
      Usa el dedo, una pluma o el mouse.
    </p>
    <canvas
      ref="canvas"
      class="h-56 w-full touch-none rounded-md border border-dashed border-border bg-card sm:h-64"
      role="img"
      aria-label="Recuadro para dibujar la firma"
      @pointerdown.prevent="start"
      @pointermove.prevent="move"
      @pointerup="end"
      @pointercancel="end"
      @pointerleave="end"
    />
    <div class="flex flex-wrap justify-end gap-2">
      <UiButton :disabled="busy" @click="emit('cancel')">Cancelar</UiButton>
      <UiButton :disabled="busy || !hasInk" @click="clear">Borrar</UiButton>
      <UiButton variant="primary" :disabled="busy || !hasInk" @click="sign">{{ busy ? 'Firmando…' : 'Firmar' }}</UiButton>
    </div>
  </div>
</template>
