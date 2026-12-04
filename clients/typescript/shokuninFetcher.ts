export type ShokuninFetcherExtraProps = {
  /**
   * Keep empty so `@openapi-codegen/typescript` leaves generated component signatures stable.
   * Configure baseUrl, bearer token, and custom fetch via `configureShokuninClient(...)` or
   * `createShokuninClient(...)` in `index.ts`.
   **/
};

export type ShokuninFetchFn = typeof globalThis.fetch;

export type ShokuninClientConfig = {
  /** Base URL of the Shokunin HTTP host (for example "http://127.0.0.1:5055" or "https://api.example.com/shokunin"). */
  baseUrl: string;
  /** Optional static or async bearer token provider (OIDC JWT or desktop LocalToken). */
  getAccessToken?: () =>
    | string
    | null
    | undefined
    | Promise<string | null | undefined>;
  /** Optional custom fetch implementation (defaults to `globalThis.fetch`). */
  fetch?: ShokuninFetchFn;
  /** Optional default headers merged into every request before per-call headers. */
  defaultHeaders?: Record<string, string>;
};

let globalConfig: ShokuninClientConfig = {
  baseUrl: "http://localhost:5199",
};

/** Sets default configuration used by the generated endpoint functions in `shokuninComponents.ts`. */
export function configureShokuninClient(
  config: Partial<ShokuninClientConfig>,
): void {
  globalConfig = {
    ...globalConfig,
    ...config,
    defaultHeaders: config.defaultHeaders
      ? { ...globalConfig.defaultHeaders, ...config.defaultHeaders }
      : globalConfig.defaultHeaders,
  };
}

/** Returns a shallow copy of the current default client configuration. */
export function getShokuninClientConfig(): Readonly<ShokuninClientConfig> {
  return { ...globalConfig };
}

export type ErrorWrapper<TError> =
  | TError
  | { status: "unknown"; payload: string }
  | { status: number; payload: unknown };

export type ShokuninFetcherOptions<TBody, THeaders, TQueryParams, TPathParams> =
  {
    url: string;
    method: string;
    body?: TBody;
    headers?: THeaders;
    queryParams?: TQueryParams;
    pathParams?: TPathParams;
    signal?: AbortSignal;
    /** Optional per-call configuration override (used by `createShokuninClient`). */
    clientConfig?: Partial<ShokuninClientConfig>;
  } & ShokuninFetcherExtraProps;

export async function shokuninFetch<
  TData,
  TError,
  TBody extends {} | FormData | undefined | null,
  THeaders extends {},
  TQueryParams extends {},
  TPathParams extends {},
>({
  url,
  method,
  body,
  headers,
  pathParams,
  queryParams,
  signal,
  clientConfig,
}: ShokuninFetcherOptions<
  TBody,
  THeaders,
  TQueryParams,
  TPathParams
>): Promise<TData> {
  let error: ErrorWrapper<TError>;
  const effectiveConfig: ShokuninClientConfig = {
    ...globalConfig,
    ...clientConfig,
    defaultHeaders: {
      ...globalConfig.defaultHeaders,
      ...clientConfig?.defaultHeaders,
    },
  };

  const fetchFn = effectiveConfig.fetch ?? globalThis.fetch;
  if (typeof fetchFn !== "function") {
    throw {
      status: "unknown" as const,
      payload: "No fetch implementation available in this runtime.",
    };
  }

  try {
    const requestHeaders: Record<string, string> = {
      "Content-Type": "application/json",
      ...effectiveConfig.defaultHeaders,
      ...(headers as Record<string, string> | undefined),
    };

    const hasAuthorizationHeader = Object.keys(requestHeaders).some(
      (k) => k.toLowerCase() === "authorization",
    );
    if (!hasAuthorizationHeader && effectiveConfig.getAccessToken) {
      const token = await effectiveConfig.getAccessToken();
      if (token && token.trim().length > 0) {
        requestHeaders["Authorization"] = `Bearer ${token.trim()}`;
      }
    }

    /**
     * As the fetch API is being used, when multipart/form-data is specified
     * the Content-Type header must be deleted so that the browser can set
     * the correct boundary.
     * https://developer.mozilla.org/en-US/docs/Web/API/FormData/Using_FormData_Objects#sending_files_using_a_formdata_object
     */
    if (
      requestHeaders["Content-Type"]
        ?.toLowerCase()
        .includes("multipart/form-data")
    ) {
      delete requestHeaders["Content-Type"];
    }

    const normalizedBaseUrl = effectiveConfig.baseUrl.replace(/\/+$/, "");
    const resolvedPath = resolveUrl(
      url,
      queryParams as Record<string, unknown> | undefined,
      pathParams as Record<string, unknown> | undefined,
    );

    const response = await fetchFn(`${normalizedBaseUrl}${resolvedPath}`, {
      signal,
      method: method.toUpperCase(),
      body: body
        ? body instanceof FormData
          ? body
          : JSON.stringify(body)
        : undefined,
      headers: requestHeaders,
    });

    if (!response.ok) {
      try {
        const payload = await response.json();
        error = { status: response.status, payload };
      } catch (e) {
        error = {
          status: "unknown" as const,
          payload:
            e instanceof Error
              ? `Unexpected error (${e.message})`
              : "Unexpected error",
        };
      }
    } else if (response.status === 204) {
      return undefined as TData;
    } else if (response.headers.get("content-type")?.includes("json")) {
      return (await response.json()) as TData;
    } else {
      return (await response.blob()) as unknown as TData;
    }
  } catch (e) {
    const errorObject: Error = {
      name: "unknown" as const,
      message:
        e instanceof Error ? `Network error (${e.message})` : "Network error",
      stack: e as string,
    };
    throw errorObject;
  }
  throw error;
}

const resolveUrl = (
  url: string,
  queryParams: Record<string, unknown> = {},
  pathParams: Record<string, unknown> = {},
) => {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(queryParams)) {
    if (value !== undefined && value !== null) {
      params.append(key, String(value));
    }
  }
  const query = params.toString();
  const queryString = query.length > 0 ? `?${query}` : "";
  const resolvedPath = url.replace(/\{\w*\}/g, (key) => {
    const raw = pathParams[key.slice(1, -1)];
    return raw === undefined || raw === null ? "" : encodeURIComponent(String(raw));
  });
  return `${resolvedPath}${queryString}`;
};
