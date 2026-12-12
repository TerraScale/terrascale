FROM docker.io/library/node:24-alpine@sha256:0b019592717d952c939500c73f855a8441f7b6d0b9ad4b4cdcaf086c7de477c4
WORKDIR /app
COPY --chown=node:node server.ts ./
USER node
EXPOSE 8080
CMD ["node", "server.ts"]
