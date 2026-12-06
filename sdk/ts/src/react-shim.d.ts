declare module 'react' {
  export type ReactNode =
    | ReactElement
    | string
    | number
    | bigint
    | boolean
    | null
    | undefined
    | Iterable<ReactNode>
    | PromiseLike<ReactNode>;

  export interface ReactElement<P = unknown> {
    readonly type: unknown;
    readonly props: P;
    readonly key: string | null;
  }

  export type DependencyList = readonly unknown[];

  export type SetStateAction<S> = S | ((previous: S) => S);

  export type Dispatch<A> = (value: A) => void;

  export interface MutableRefObject<T> {
    current: T;
  }

  export interface ProviderProps<T> {
    readonly value: T;
    readonly children?: ReactNode | undefined;
  }

  export type Provider<T> = (props: ProviderProps<T>) => ReactNode;

  export interface Context<T> {
    readonly Provider: Provider<T>;
    displayName?: string | undefined;
  }

  export function createContext<T>(defaultValue: T): Context<T>;

  export function createElement<P extends object>(
    type: string | ((props: P) => ReactNode),
    props?: P | null,
    ...children: ReactNode[]
  ): ReactElement<P>;

  export function useContext<T>(context: Context<T>): T;

  export function useEffect(effect: () => void | (() => void), deps?: DependencyList): void;

  export function useMemo<T>(factory: () => T, deps: DependencyList): T;

  export function useCallback<T extends (...args: never[]) => unknown>(callback: T, deps: DependencyList): T;

  export function useRef<T>(initialValue: T): MutableRefObject<T>;

  export function useState<S>(initialState: S | (() => S)): [S, Dispatch<SetStateAction<S>>];

  export function useSyncExternalStore<T>(
    subscribe: (onStoreChange: () => void) => () => void,
    getSnapshot: () => T,
    getServerSnapshot?: () => T,
  ): T;
}
