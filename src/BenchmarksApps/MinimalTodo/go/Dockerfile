# syntax=docker/dockerfile:1
FROM golang:1.27.1 AS build
WORKDIR /src
COPY go.mod ./
RUN go mod download
COPY . .
RUN CGO_ENABLED=0 GOOS=linux go build -trimpath -ldflags="-s -w" -o /out/minimaltodo .

FROM alpine:latest
RUN adduser -D -H -u 10001 app
COPY --from=build /out/minimaltodo /usr/local/bin/minimaltodo
USER 10001
ENV PORT=8080
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/minimaltodo"]
