import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";

type RecordedInfinitePayLink = {
  readonly orderNsu: string;
  readonly slug: string;
  readonly amount: number;
  readonly handle: string;
};

type RecordedMercadoPagoPreference = {
  readonly id: string;
  readonly externalReference: string;
  readonly amount: number;
  readonly currencyId: string;
};

const apiVersion = "v1";

export class PaymentProvidersMock {
  readonly baseUrl: string;
  readonly #server: Server;
  readonly #ipLinks = new Map<string, RecordedInfinitePayLink>();
  readonly #ipPaid = new Set<string>();
  readonly #mpPreferences = new Map<string, RecordedMercadoPagoPreference>();
  readonly #mpPayments = new Map<string, { readonly status: string; readonly externalReference: string; readonly amount: number; readonly currencyId: string }>();
  #seq = 0;
  #closed = false;

  private constructor(server: Server, port: number) {
    this.#server = server;
    this.baseUrl = `http://127.0.0.1:${port}`;
  }

  static async start(): Promise<PaymentProvidersMock> {
    let instance: PaymentProvidersMock | undefined;
    const server = createServer((req, res) => {
      const chunks: Buffer[] = [];
      req.on("data", (chunk: Buffer) => chunks.push(chunk));
      req.on("end", () => {
        const raw = Buffer.concat(chunks).toString("utf8");
        const method = req.method ?? "GET";
        const url = new URL(req.url ?? "/", "http://127.0.0.1");
        const pathname = url.pathname;
        const json = (status: number, body: unknown): void => {
          res.writeHead(status, { "content-type": "application/json" });
          res.end(JSON.stringify(body));
        };
        if (instance === undefined) {
          json(503, { error: "starting" });
          return;
        }
        let body: Record<string, unknown> = {};
        if (raw.length > 0) {
          try {
            const parsed: unknown = JSON.parse(raw);
            if (typeof parsed === "object" && parsed !== null) {
              body = parsed as Record<string, unknown>;
            }
          } catch {
            json(400, { error: "invalid_json" });
            return;
          }
        }
        if (method === "POST" && pathname === "/invoices/public/checkout/links") {
          const orderNsu = typeof body["order_nsu"] === "string" ? body["order_nsu"] : "";
          const handle = typeof body["handle"] === "string" ? body["handle"] : "";
          const items = Array.isArray(body["items"]) ? body["items"] : [];
          const first = typeof items[0] === "object" && items[0] !== null ? (items[0] as Record<string, unknown>) : {};
          const price = typeof first["price"] === "number" ? first["price"] : 0;
          const slug = `ipslug_${++instance.#seq}`;
          instance.#ipLinks.set(orderNsu, { orderNsu, slug, amount: price, handle });
          json(200, { url: `${instance.baseUrl}/mock-ip/${slug}`, invoice_slug: slug, order_nsu: orderNsu });
          return;
        }
        if (method === "POST" && pathname === "/invoices/public/checkout/payment_check") {
          const orderNsu = typeof body["order_nsu"] === "string" ? body["order_nsu"] : "";
          const tx = typeof body["transaction_nsu"] === "string" ? body["transaction_nsu"] : "";
          const link = instance.#ipLinks.get(orderNsu);
          const paid = link !== undefined && instance.#ipPaid.has(orderNsu);
          json(200, {
            success: true,
            paid,
            amount: link?.amount ?? 0,
            paid_amount: paid ? (link?.amount ?? 0) : 0,
            installments: 1,
            capture_method: "pix",
            order_nsu: orderNsu,
            transaction_nsu: tx,
            receipt_url: `${instance.baseUrl}/mock-ip/receipt/${tx}`,
          });
          return;
        }
        if (method === "POST" && pathname === "/checkout/preferences") {
          const externalReference = typeof body["external_reference"] === "string" ? body["external_reference"] : "";
          const items = Array.isArray(body["items"]) ? body["items"] : [];
          const first = typeof items[0] === "object" && items[0] !== null ? (items[0] as Record<string, unknown>) : {};
          const unitPrice = typeof first["unit_price"] === "number" ? first["unit_price"] : 0;
          const currencyId = typeof first["currency_id"] === "string" ? first["currency_id"] : "BRL";
          const id = `pref_${++instance.#seq}`;
          instance.#mpPreferences.set(externalReference, { id, externalReference, amount: unitPrice, currencyId });
          json(201, {
            id,
            init_point: `${instance.baseUrl}/mock-mp/live/${id}`,
            sandbox_init_point: `${instance.baseUrl}/mock-mp/sandbox/${id}`,
          });
          return;
        }
        const mpPaymentsPrefix = `/${apiVersion}/payments/`;
        if (method === "GET" && pathname.startsWith(mpPaymentsPrefix)) {
          const paymentId = decodeURIComponent(pathname.slice(mpPaymentsPrefix.length));
          const payment = instance.#mpPayments.get(paymentId);
          if (payment === undefined) {
            json(404, { message: "not found" });
            return;
          }
          json(200, {
            id: paymentId,
            status: payment.status,
            external_reference: payment.externalReference,
            currency_id: payment.currencyId,
            transaction_amount: payment.amount,
            date_approved: new Date().toISOString(),
          });
          return;
        }
        if (method === "POST" && pathname === `/${apiVersion}/checkouts/`) {
          const id = `chk_polar_${++instance.#seq}`;
          json(201, { id, url: `${instance.baseUrl}/mock-polar/checkout/${id}` });
          return;
        }
        if (method === "POST" && pathname === `/${apiVersion}/customer-sessions/`) {
          const id = `cs_polar_${++instance.#seq}`;
          json(201, { customer_portal_url: `${instance.baseUrl}/mock-polar/portal/${id}` });
          return;
        }
        json(404, { error: "not_found", method, pathname });
      });
    });
    await new Promise<void>((resolve, reject) => {
      server.once("error", reject);
      server.listen(0, "127.0.0.1", () => {
        server.off("error", reject);
        resolve();
      });
    });
    const address = server.address() as AddressInfo;
    instance = new PaymentProvidersMock(server, address.port);
    return instance;
  }

  lastInfinitePayLink(): RecordedInfinitePayLink | undefined {
    let last: RecordedInfinitePayLink | undefined;
    for (const item of this.#ipLinks.values()) {
      last = item;
    }
    return last;
  }

  markInfinitePayPaid(orderNsu: string): void {
    this.#ipPaid.add(orderNsu);
  }

  lastMercadoPagoPreference(): RecordedMercadoPagoPreference | undefined {
    let last: RecordedMercadoPagoPreference | undefined;
    for (const item of this.#mpPreferences.values()) {
      last = item;
    }
    return last;
  }

  registerMercadoPagoPayment(
    paymentId: string,
    externalReference: string,
    amount: number,
    currencyId = "BRL",
    status = "approved",
  ): void {
    this.#mpPayments.set(paymentId, { status, externalReference, amount, currencyId });
  }

  async close(): Promise<void> {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    this.#server.closeAllConnections();
    await new Promise<void>((resolve) => {
      this.#server.close(() => resolve());
    });
  }
}
