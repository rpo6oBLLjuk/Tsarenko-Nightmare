using UnityEngine;

public class CameraController : MonoBehaviour
{
    [SerializeField] Camera _camera;
    [SerializeField] Transform _cameraTarget;

    [SerializeField] float _lerpValue = 0.1f;


    private void Update()
    {
        _camera.transform.position = Vector3.Lerp(_camera.transform.position, _cameraTarget.position, _lerpValue);
        _camera.transform.rotation = Quaternion.Lerp(_camera.transform.rotation, _cameraTarget.rotation, _lerpValue);
    }
}
