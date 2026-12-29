import { createHash, createPublicKey, generateKeyPairSync, randomBytes, sign, type KeyObject } from "node:crypto";
import { obj, str, type JsonObject } from "./assert.ts";
import { expectJson, type HttpClient } from "./http.ts";

const bytes = (value: Buffer): Buffer => Buffer.concat([Buffer.from(value.length < 24 ? [0x40 | value.length] : [0x58, value.length]), value]);

const text = (value: string): Buffer => Buffer.concat([Buffer.from([0x60 | value.length]), Buffer.from(value)]);

const sha256 = (value: string | Buffer): Buffer => createHash("sha256").update(value).digest();

export class Passkey {
  readonly #id = randomBytes(16);
  readonly #key: KeyObject;
  readonly #rpHash: Buffer;
  readonly #origin: string;
  #uses = 0;

  private constructor(key: KeyObject, rpId: string, origin: string) {
    this.#key = key;
    this.#rpHash = sha256(rpId);
    this.#origin = origin;
  }

  static async register(http: HttpClient, token: string, password: string): Promise<Passkey> {
    const options = expectJson(await http.post("/auth/passkeys/register/options", { password }, { token }), 200, "passkey options");
    const { publicKey, privateKey } = generateKeyPairSync("ec", { namedCurve: "prime256v1" });
    const passkey = new Passkey(privateKey, str(obj(options["rp"], "rp")["id"], "rp.id"), new URL(http.baseUrl).origin);
    const jwk = publicKey.export({ format: "jwk" });
    const cose = Buffer.concat([
      Buffer.from([0xa5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21]), bytes(Buffer.from(str(jwk["x"], "jwk.x"), "base64url")),
      Buffer.from([0x22]), bytes(Buffer.from(str(jwk["y"], "jwk.y"), "base64url")),
    ]);
    const data = Buffer.concat([passkey.#rpHash, Buffer.from([0x45]), Buffer.alloc(20), Buffer.from([0, passkey.#id.length]), passkey.#id, cose]);
    expectJson(await http.post("/auth/passkeys/register/verify", {
      challengeId: str(options["challengeId"], "challengeId"),
      name: "Key",
      credentialId: passkey.#id.toString("base64url"),
      clientDataJson: passkey.#clientData("webauthn.create", options).toString("base64url"),
      attestationObject: Buffer.concat([Buffer.from([0xa2]), text("fmt"), text("none"), text("authData"), bytes(data)]).toString("base64url"),
    }, { token }), 201, "register passkey");
    return passkey;
  }

  static create(rpId: string, origin: string): Passkey {
    const { privateKey } = generateKeyPairSync("ec", { namedCurve: "prime256v1" });
    return new Passkey(privateKey, rpId, origin);
  }

  get cose(): string {
    const jwk = createPublicKey(this.#key).export({ format: "jwk" });
    return Buffer.concat([
      Buffer.from([0xa5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21]), bytes(Buffer.from(str(jwk["x"], "jwk.x"), "base64url")),
      Buffer.from([0x22]), bytes(Buffer.from(str(jwk["y"], "jwk.y"), "base64url")),
    ]).toString("base64url");
  }

  get id(): string {
    return this.#id.toString("base64url");
  }

  attest(options: JsonObject): JsonObject {
    const data = Buffer.concat([this.#rpHash, Buffer.from([0x45]), Buffer.alloc(20), Buffer.from([0, this.#id.length]), this.#id, Buffer.from(this.cose, "base64url")]);
    return {
      credentialId: this.id,
      clientDataJson: this.#clientData("webauthn.create", options).toString("base64url"),
      attestationObject: Buffer.concat([Buffer.from([0xa2]), text("fmt"), text("none"), text("authData"), bytes(data)]).toString("base64url"),
    };
  }

  assert(options: JsonObject): JsonObject {
    const { challengeId: _, ...rest } = this.answer({ ...options, challengeId: "-" });
    return rest;
  }

  answer(options: JsonObject): JsonObject {
    this.#uses++;
    const client = this.#clientData("webauthn.get", options);
    const data = Buffer.concat([this.#rpHash, Buffer.from([0x05, 0, 0, 0, this.#uses])]);
    return {
      challengeId: str(options["challengeId"], "challengeId"),
      credentialId: this.#id.toString("base64url"),
      clientDataJson: client.toString("base64url"),
      authenticatorData: data.toString("base64url"),
      signature: sign("sha256", Buffer.concat([data, sha256(client)]), this.#key).toString("base64url"),
    };
  }

  #clientData(type: string, options: JsonObject): Buffer {
    return Buffer.from(JSON.stringify({ type, challenge: str(options["challenge"], "challenge"), origin: this.#origin }));
  }
}
