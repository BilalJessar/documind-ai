FROM alpine:3.24
# CPU-only server and CLI for the local stack.
RUN apk add --no-cache ollama ca-certificates
# Alpine ships the base library without the versioned name used by the CPU backends.
RUN ln -s /usr/lib/ollama/libggml-base.so /usr/lib/libggml-base.so.0
ENV HOME=/data
WORKDIR /data
ENTRYPOINT ["ollama"]
CMD ["serve"]
