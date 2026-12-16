<script setup lang="ts">
import { RouterLink } from 'vue-router'

// Firma de la app: el código de inventario se ve como la etiqueta física pegada en cada equipo
// (placa blanca, filo superior grueso, cifras de ancho fijo), igual que la del login. Se usa donde
// el código identifica al equipo (listas, fichas, tarjetas), no dentro de una frase.
const props = withDefaults(
  defineProps<{
    code: string
    // Con destino, la etiqueta es el enlace a la ficha del activo.
    to?: string
    size?: 'md' | 'lg'
  }>(),
  { to: undefined, size: 'md' },
)

const base =
  'inline-flex items-center rounded border border-border bg-card font-mono tabular-nums leading-none text-foreground whitespace-nowrap'
const sizes = {
  md: 'border-t-2 border-t-foreground px-1.5 py-1 text-[0.8125rem]',
  lg: 'border-t-4 border-t-foreground px-2.5 py-1.5 text-2xl font-medium',
}
// En pantallas táctiles el enlace mide 44 px de alto (área cómoda de tocar).
const linkClasses =
  'max-md:min-h-[44px] max-md:px-2 transition-colors duration-150 hover:border-accent hover:border-t-accent hover:text-primary focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring'
</script>

<template>
  <RouterLink v-if="props.to" :to="props.to" :class="[base, sizes[props.size], linkClasses]">{{ props.code }}</RouterLink>
  <span v-else :class="[base, sizes[props.size]]">{{ props.code }}</span>
</template>
