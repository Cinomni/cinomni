import { admin, baseURL, keepOutOfTheLog } from './env'

export class ApiFailure extends Error {
  constructor(
    readonly status: number,
    readonly method: string,
    readonly path: string,
    readonly body: string,
  ) {
    super(`${method} ${path} answered ${status}: ${body.slice(0, 300)}`)
  }
}

/**
 * The product's own HTTP API, for the parts of a journey that are set-up or verification and not the
 * thing being proved: creating an account, reading back what the screen claims was saved. What a
 * journey is about is always done through the screen.
 */
export class Api {
  constructor(readonly token: string | null = null) {}

  /** Signs in and returns a client carrying the session. */
  static async login(username: string, password: string): Promise<Api> {
    const response = await rawRequest('POST', '/api/identity/login', { username, password })
    if (response.status !== 200) throw new ApiFailure(response.status, 'POST', '/api/identity/login', response.text)
    return new Api(keepOutOfTheLog((JSON.parse(response.text) as { token: string }).token))
  }

  /**
   * The administrator of this run: created through the setup route when the installation has none yet,
   * signed in otherwise. A journey that does not care about the first-run screen starts here.
   */
  static async admin(): Promise<Api> {
    const required = await rawRequest('GET', '/api/identity/setup-required')
    if ((JSON.parse(required.text) as { setupRequired: boolean }).setupRequired) {
      const created = await rawRequest('POST', '/api/identity/setup', {
        username: admin.username,
        password: admin.password,
      })
      if (created.status >= 300) throw new ApiFailure(created.status, 'POST', '/api/identity/setup', created.text)
    }
    return Api.login(admin.username, admin.password)
  }

  async request(method: string, path: string, body?: unknown): Promise<{ status: number; json: unknown; text: string }> {
    const response = await rawRequest(method, path, body, this.token)
    return { status: response.status, text: response.text, json: response.text ? safeJson(response.text) : null }
  }

  async get<T>(path: string): Promise<T> {
    return this.ok<T>('GET', path)
  }

  async post<T = unknown>(path: string, body?: unknown): Promise<T> {
    return this.ok<T>('POST', path, body)
  }

  async put<T = unknown>(path: string, body?: unknown): Promise<T> {
    return this.ok<T>('PUT', path, body)
  }

  private async ok<T>(method: string, path: string, body?: unknown): Promise<T> {
    const result = await this.request(method, path, body)
    if (result.status >= 300) throw new ApiFailure(result.status, method, path, result.text)
    return result.json as T
  }
}

function safeJson(text: string): unknown {
  try {
    return JSON.parse(text)
  } catch {
    return text
  }
}

async function rawRequest(method: string, path: string, body?: unknown, token?: string | null) {
  // A host that was just restarted can drop the first connection it is offered; asking again is what a
  // person does too. Only a transport failure is retried: an answer, whatever it says, is final.
  for (let attempt = 1; ; attempt++) {
    try {
      const response = await fetch(baseURL + path, {
        method,
        headers: {
          ...(body === undefined ? {} : { 'content-type': 'application/json' }),
          ...(token ? { authorization: `Bearer ${token}` } : {}),
        },
        body: body === undefined ? undefined : JSON.stringify(body),
      })
      return { status: response.status, text: await response.text() }
    } catch (error) {
      if (attempt >= 5) throw error
      await new Promise((resolve) => setTimeout(resolve, 500 * attempt))
    }
  }
}

/** The loopback-only control surface of the test host. */
export async function control<T = unknown>(method: 'GET' | 'POST', path: string, body?: unknown): Promise<T> {
  const response = await rawRequest(method, `/__e2e${path}`, body)
  if (response.status >= 300) throw new ApiFailure(response.status, method, `/__e2e${path}`, response.text)
  return safeJson(response.text) as T
}
