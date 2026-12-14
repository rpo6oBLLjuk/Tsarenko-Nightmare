using System;
using System.Collections.Generic;
using UnityEngine;

public class CameraController : MonoBehaviour
{
    [SerializeField] Camera _camera;
    [SerializeField] Transform _cameraTarget;

    [SerializeField, Range(0, 1)] float _lerpValue = 0.1f;

    [SerializeField, Range(1, 50)] int _bufferSize = 10;
    private readonly Queue<(Vector3 pos, Quaternion rot)> _buffer = new();


    private void Update()
    {
        _buffer.Enqueue((_cameraTarget.position, _cameraTarget.rotation));
        if (_buffer.Count > _bufferSize)
            _buffer.Dequeue();

        Vector3 targetPos = Vector3.zero;
        Quaternion targetRot = Quaternion.identity;
        int index = 0;

        foreach (var (pos, rot) in _buffer)
        {
            targetPos += pos;
            index++;
            targetRot = Quaternion.Slerp(targetRot, rot, 1f / index);
        }
        targetPos /= _buffer.Count;


        _camera.transform.position = Vector3.Lerp(_camera.transform.position, targetPos, _lerpValue);
        _camera.transform.rotation = Quaternion.Lerp(_camera.transform.rotation, targetRot, _lerpValue);
    }
}