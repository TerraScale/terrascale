export class Random {
  #state: number;

  constructor(seed: number) {
    this.#state = seed >>> 0;
  }

  next(): number {
    this.#state = (this.#state + 0x6d2b79f5) >>> 0;
    let t = this.#state;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4_294_967_296;
  }

  int(limit: number): number {
    return Math.floor(this.next() * limit);
  }

  skewed(limit: number): number {
    return Math.floor(limit * this.next() ** 3);
  }

  pick<T>(values: readonly T[]): T {
    return values[this.int(values.length)] as T;
  }
}

const syllables = ["ka", "lo", "mi", "ren", "to", "vas", "el", "dor", "shi", "na", "pra", "qu", "bel", "ov", "ter", "zu", "gan", "fi", "mer", "ost"];

export const vocabulary: readonly string[] = Array.from({ length: 3_000 }, (_, index) => {
  const first = syllables[index % 20] ?? "";
  const second = syllables[Math.floor(index / 20) % 20] ?? "";
  const third = syllables[Math.floor(index / 400) % 20] ?? "";
  return `${first}${second}${third}`;
});

export function words(random: Random, count: number): string {
  const parts: string[] = [];
  for (let i = 0; i < count; i++) {
    parts.push(vocabulary[random.skewed(vocabulary.length)] ?? "");
  }
  return parts.join(" ");
}
