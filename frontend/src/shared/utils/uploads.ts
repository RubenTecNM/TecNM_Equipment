// Subida cuya respuesta no llegó (red caída, API reiniciándose): no se sabe si el servidor alcanzó a guardarla.
// Lógica pura: se prueba con node --test.

interface SavedDocument {
  documentId: number
  sizeBytes: number
  mimeType: string
  createdBy: number | null
}

/** Sin respuesta del servidor (0) o respuesta del proxy con la API caída. Cualquier otro estado sí es una respuesta. */
export function isUncertain(status: number): boolean {
  return status === 0 || (status >= 502 && status <= 504)
}

/**
 * El documento que dejó esa subida, si se guardó: uno que no estaba antes, de la misma persona, tipo y tamaño.
 * El nombre no se compara porque el servidor lo limpia.
 */
export function findSaved<T extends SavedDocument>(
  knownIds: ReadonlySet<number>,
  documents: readonly T[],
  file: { size: number; type: string },
  userId: number | undefined,
): T | undefined {
  return documents.find(
    (d) => !knownIds.has(d.documentId) && d.createdBy === userId && d.sizeBytes === file.size && d.mimeType === file.type,
  )
}
