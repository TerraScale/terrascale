import type { GuestEnv } from "./context.ts";
import { err, ok, type HostError, type Result } from "./result.ts";
import type { PaymentConfirmInput, PaymentConfirmOutcome, PaymentQuote, PaymentQuoteInput } from "./types.ts";

export type PaymentQuoteHandler = (
  input: PaymentQuoteInput,
  env: GuestEnv,
) => Promise<Result<PaymentQuote, HostError>> | Result<PaymentQuote, HostError>;
export type PaymentConfirmHandler = (
  input: PaymentConfirmInput,
  env: GuestEnv,
) => Promise<Result<PaymentConfirmOutcome, HostError>> | Result<PaymentConfirmOutcome, HostError>;
export interface PaymentHandlers {
  readonly quote: PaymentQuoteHandler;
  readonly confirm: PaymentConfirmHandler;
}

export const MAX_PAYMENT_AMOUNT = 99_999_999;
const CURRENCY_RE = /^[A-Za-z]{3}$/;

export function validatePaymentQuote(
  quote: PaymentQuote,
  expectedReference: string,
): Result<PaymentQuote, HostError> {
  if (quote.reference !== expectedReference) {
    return err({
      code: "invalid_request",
      message: "Payment quote reference must match the requested reference.",
      retryable: false,
    });
  }
  if (
    typeof quote.amount !== "number" ||
    !Number.isInteger(quote.amount) ||
    quote.amount < 1 ||
    quote.amount > MAX_PAYMENT_AMOUNT
  ) {
    return err({
      code: "invalid_request",
      message: `Payment amount must be an integer between 1 and ${MAX_PAYMENT_AMOUNT}.`,
      retryable: false,
    });
  }
  if (!CURRENCY_RE.test(quote.currency)) {
    return err({
      code: "invalid_request",
      message: "Payment currency must be 3 ASCII letters.",
      retryable: false,
    });
  }
  const title = quote.title.trim();
  if (title.length === 0 || quote.title.length > 256) {
    return err({
      code: "invalid_request",
      message: "Payment title must be 1 to 256 characters.",
      retryable: false,
    });
  }
  const out: {
    reference: string;
    amount: number;
    currency: string;
    title: string;
    language?: "pt-BR" | "en";
  } = {
    reference: quote.reference,
    amount: quote.amount,
    currency: quote.currency.toLowerCase(),
    title: quote.title,
  };
  if (quote.language !== undefined) {
    out.language = quote.language === "pt-BR" ? "pt-BR" : "en";
  }
  return ok(out);
}
