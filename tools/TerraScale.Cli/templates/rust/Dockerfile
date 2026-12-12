FROM docker.io/library/rust:1.99-alpine@sha256:44819b27be4c97b0e4d7203bd2e02c4820f97700211b6a37fb4c246a2de59383 AS build
WORKDIR /app
COPY Cargo.toml Cargo.lock ./
COPY src/ src/
RUN cargo build --locked --release

FROM scratch
COPY --from=build /app/target/release/regional-app /server
USER 65532:65532
EXPOSE 8080
ENTRYPOINT ["/server"]
