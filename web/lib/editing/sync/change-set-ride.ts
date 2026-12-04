/**
 * A staged AI-assist change set the person just applied rides on the NEXT document save: the server marks it accepted in the same
 * transaction as that write, and only when the write commits on the change set's own base revision. So "accepted" means "applied",
 * never "clicked". One slot per page: applying a second set before the first saved replaces it (the first stays pending and expires).
 */
let riding: string | null = null;
let ridingSeen: number | undefined;

/** `seen`: for a set an assistant staged over MCP, how many actions it held when loaded; later ones are not accepted by this save. */
export function rideChangeSetOnNextSave(id: string, seen?: number): void {
  riding = id;
  ridingSeen = seen;
}

/** The loaded revision of the riding MCP set, if it has one. */
export const peekChangeSetSeen = (): number | undefined => ridingSeen;

/** The id the next save carries, if any. */
export const peekChangeSetRide = (): string | null => riding;

/** The save that carried `id` succeeded (or the server answered for it): stop riding. */
export function clearChangeSetRide(id: string): void {
  if (riding === id) {
    riding = null;
    ridingSeen = undefined;
  }
}
