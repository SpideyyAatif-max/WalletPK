"use client";

import { Camera, Loader2, ScanFace } from "lucide-react";
import { useCallback, useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Alert } from "@/components/ui/card";

/** What the person is asked to do while a frame is taken: moving is what tells a live face from a photo. */
export const LIVENESS_PROMPTS = ["Look straight at the camera", "Blink slowly", "Turn your head a little to the left"] as const;

/** Pause on each prompt before its frame is taken, so the person has time to follow it. */
const PROMPT_MS = 1_400;

/** Small JPEGs are plenty for a face match and keep the upload light on a slow connection. */
const FRAME_WIDTH = 480;

/**
 * The face check (M10.F3): opens the front camera, walks the person through the liveness prompts and takes one
 * frame per prompt. The frames go to NADRA through Identity to be matched with the photo for the user's CNIC;
 * they are not stored by WalletPK.
 */
export function FaceCheck({ onFrames, busy }: { onFrames: (frames: string[]) => void; busy: boolean }) {
  const video = useRef<HTMLVideoElement>(null);
  const stream = useRef<MediaStream | null>(null);
  const [state, setState] = useState<"idle" | "starting" | "ready" | "capturing" | "error">("idle");
  const [prompt, setPrompt] = useState(0);
  const [error, setError] = useState<string | null>(null);

  const stop = useCallback(() => {
    stream.current?.getTracks().forEach((track) => track.stop());
    stream.current = null;
  }, []);

  useEffect(() => stop, [stop]);

  async function start() {
    setError(null);
    setState("starting");
    try {
      if (!navigator.mediaDevices?.getUserMedia) throw new Error("This browser cannot use the camera.");
      stream.current = await navigator.mediaDevices.getUserMedia({ video: { facingMode: "user", width: { ideal: 640 } }, audio: false });
      if (video.current) {
        video.current.srcObject = stream.current;
        await video.current.play();
      }
      setState("ready");
    } catch (cause) {
      stop();
      setState("error");
      setError(
        cause instanceof DOMException && cause.name === "NotAllowedError"
          ? "Camera access was refused. Allow the camera for this site, or approve the payment on your other phone."
          : cause instanceof Error
            ? cause.message
            : "The camera could not be started.",
      );
    }
  }

  function frame(): string | null {
    const element = video.current;
    if (!element || element.videoWidth === 0) return null;
    const canvas = document.createElement("canvas");
    canvas.width = FRAME_WIDTH;
    canvas.height = Math.round((element.videoHeight / element.videoWidth) * FRAME_WIDTH);
    canvas.getContext("2d")?.drawImage(element, 0, 0, canvas.width, canvas.height);
    return canvas.toDataURL("image/jpeg", 0.7);
  }

  async function capture() {
    setState("capturing");
    const frames: string[] = [];
    for (let i = 0; i < LIVENESS_PROMPTS.length; i++) {
      setPrompt(i);
      await new Promise((resolve) => setTimeout(resolve, PROMPT_MS));
      const taken = frame();
      if (taken) frames.push(taken);
    }

    stop();
    if (frames.length < LIVENESS_PROMPTS.length) {
      setState("error");
      setError("The camera did not give a picture. Try again in better light.");
      return;
    }

    setState("idle");
    onFrames(frames);
  }

  return (
    <div className="space-y-3">
      <div className="relative mx-auto aspect-[3/4] w-full max-w-60 overflow-hidden rounded-2xl bg-ink-900">
        <video ref={video} className={state === "ready" || state === "capturing" ? "h-full w-full -scale-x-100 object-cover" : "hidden"} playsInline muted aria-label="Camera preview" />
        {state !== "ready" && state !== "capturing" && (
          <div className="absolute inset-0 grid place-items-center text-ink-300">
            {state === "starting" || busy ? <Loader2 className="h-8 w-8 animate-spin" aria-label="Working" /> : <ScanFace className="h-12 w-12" aria-hidden />}
          </div>
        )}
        {state === "capturing" && (
          <p className="absolute inset-x-0 bottom-0 bg-black/60 px-3 py-2 text-center text-sm font-medium text-white" role="status" aria-live="assertive">
            {LIVENESS_PROMPTS[prompt]}
          </p>
        )}
      </div>
      {error && <Alert>{error}</Alert>}
      {state === "ready" ? (
        <Button type="button" className="w-full" onClick={() => void capture()}>
          <ScanFace className="h-4 w-4" aria-hidden /> Start the check
        </Button>
      ) : (
        <Button type="button" variant="outline" className="w-full" onClick={() => void start()} loading={state === "starting" || busy} disabled={state === "capturing"}>
          <Camera className="h-4 w-4" aria-hidden /> {state === "error" ? "Try again" : "Open the camera"}
        </Button>
      )}
      <p className="text-center text-xs text-ink-500">Your face is matched with your CNIC photo at NADRA. WalletPK does not keep the pictures.</p>
    </div>
  );
}
